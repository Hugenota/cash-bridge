using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CashBridge.Simulators.Device.Cash;
using CashBridge.Simulators.Device.Journal;
using CashBridge.Simulators.Device.Platform;

namespace CashBridge.Simulators.Device.Engine;

/// <summary>
/// The device without its screen. It does one thing at a time and goes forward in small steps, see <see cref="StepAsync"/>.
/// Whatever could cause a second payment is in the journal before it happens, so a restarted device knows where it stopped:
/// a claim without an intent means that nothing came out, and an intent without a result means that nobody knows.
/// </summary>
internal sealed partial class AtmEngine(
    DeviceOptions options,
    DeviceJournal journal,
    IdentityStore identities,
    ICashDispenser dispenser,
    PlatformClient platform,
    ServerClock serverClock,
    TimeProvider clock,
    ILogger<AtmEngine> logger) : IDisposable
{
    /// <summary>Not an answer of the server. A device with a broken journal does not even ask.</summary>
    private const string JournalBroken = "journal_broken";
    /// <summary>The code was made for another device, and this one still owes the server a result.</summary>
    private const string UnfinishedWork = "unfinished_work";
    private const string SessionSetting = "session";
    private const string AbandonedSetting = "abandoned-session";
    private const string UsedCodeSetting = "used-registration-code";
    private const string SentJournalSetting = "sent-journal";
    private const int JournalBatch = 100;
    private static readonly TimeSpan ResultTime = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan UnknownResultTime = TimeSpan.FromSeconds(60);
    /// <summary>Longer than the platform lets a command wait. Without a command until then, there will be none.</summary>
    private static readonly TimeSpan CommandPatience = TimeSpan.FromSeconds(40);
    private static readonly TimeSpan StateCheckInterval = TimeSpan.FromSeconds(10);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, 1);

    private bool _started;
    private bool _isCodeRefused;

    /// <summary>Whether the server has confirmed since the start of the process that it knows no other journal of this device.</summary>
    private bool _isJournalChecked;
    private bool _isBreakReported;
    private OwnState? _own;
    private DateTimeOffset _ownCheckedAt;
    private Session? _session;
    private Outcome? _outcome;
    private bool _isDispensing;

    /// <summary>The command that the customer in front of the device is waiting for. Unknown after a restart.</summary>
    private Guid? _claimedNow;

    /// <summary>Raised after every change of <see cref="Current"/>, from any thread.</summary>
    public event Action? Changed;

    public AtmView Current { get; private set; } = Empty(options, AtmScreen.OutOfService);

    private DispensePlanner Planner => new(journal.State.Cassettes, options.MaxNotes);

    public void Dispose()
    {
        _gate.Dispose();
        _wake.Dispose();
    }

    /// <summary>Asks for the next step at once.</summary>
    public void Wake()
    {
        if (_wake.CurrentCount == 0)
        {
            try
            {
                _wake.Release();
            }
            catch (SemaphoreFullException)
            {
                // Somebody else has just done it.
            }
        }
    }

    /// <summary>Takes a step every two seconds during an operation, and less often without one.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            await StepAsync(cancellationToken);
            var pause = _session is not null || _outcome is not null ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(5);
            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            await Task.WhenAny(Task.Delay(pause, clock, waiting.Token), _wake.WaitAsync(waiting.Token));
            await waiting.CancelAsync();
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    /// <summary>
    /// Does what can be done now, and returns. Without a connection it changes nothing that matters, so the next step tries
    /// the same again.
    /// </summary>
    public Task StepAsync(CancellationToken cancellationToken) => ExclusivelyAsync(async () =>
    {
        try
        {
            await AdvanceAsync(cancellationToken);
        }
        catch (PlatformUnavailableException exception)
        {
            LogUnavailable(exception.Message);
        }

        return true;
    }, cancellationToken);

    public AmountCheck Check(long amount)
    {
        var planner = Planner;

        return new AmountCheck(planner.IsPossible(amount), planner.NearestBelow(amount), planner.NearestAbove(amount));
    }

    /// <summary>The newest entries first, starting below <paramref name="before"/>.</summary>
    public IReadOnlyList<JournalEntry> ReadJournal(long? before, int count) => journal.List(before, count);

    /// <summary>Opens a session and shows its code. Also from the screens that end without a payment, for another try.</summary>
    public Task<StartAnswer> StartAsync(long amount, CancellationToken cancellationToken) => ExclusivelyAsync(async () =>
    {
        if (_outcome is { Screen: AtmScreen.Ended or AtmScreen.CodeExpired or AtmScreen.NotDispensed })
        {
            _outcome = null;
        }

        if (View().Screen != AtmScreen.ChooseAmount || !Planner.IsPossible(amount))
        {
            return StartAnswer.NotPossible;
        }

        try
        {
            var answer = await OpenSessionAsync(new Money(amount, options.Currency), cancellationToken);
            if (answer.Value is { } opened)
            {
                _session = new Session(opened.SessionId, amount, journal.State.LastClaim)
                {
                    QrContent = opened.QrContent,
                    ExpiresAt = opened.ExpiresAt,
                };
                // Without the code. It is worth nothing after a restart, because nobody sees it then.
                journal.SaveSetting(SessionSetting, JsonSerializer.Serialize(new SavedSession(opened.SessionId, amount, journal.State.LastClaim)));

                return StartAnswer.Started;
            }

            LogSessionRefused(answer.Refusal!);
            if (answer.Refusal == Refusals.DeviceBusy)
            {
                await RestoreSessionAsync(cancellationToken);

                return StartAnswer.Busy;
            }

            await CheckOwnStateAsync(cancellationToken);
        }
        catch (PlatformUnavailableException exception)
        {
            LogUnavailable(exception.Message);
        }

        return StartAnswer.NotPossible;
    }, cancellationToken);

    /// <summary>Gives the operation up. When the bank has already agreed, the payment goes on instead.</summary>
    public Task CancelAsync(CancellationToken cancellationToken)
    {
        if (_session is { } session)
        {
            session.IsCancelled = true;
        }

        return StepAsync(cancellationToken);
    }

    /// <summary>The customer has read the result.</summary>
    public Task FinishAsync(CancellationToken cancellationToken) => ExclusivelyAsync(() =>
    {
        _outcome = null;

        return Task.FromResult(true);
    }, cancellationToken);

    /// <summary>Registers a device without a key, or gives a new one to a device whose key was revoked.</summary>
    /// <returns>The code of the refusal, or null.</returns>
    public Task<string?> RegisterAsync(string code, CancellationToken cancellationToken) =>
        ExclusivelyAsync(() => TryRegisterAsync(code, cancellationToken), cancellationToken);

    /// <summary>Fills the cassettes. Returns false during an operation.</summary>
    public Task<bool> LoadCassettesAsync(CancellationToken cancellationToken) => ExclusivelyAsync(() =>
    {
        var isPossible = identities.Current is not null && journal.BrokenAt is null && _session is null
            && journal.State is { OpenClaim: null, OpenIntent: null };
        if (isPossible)
        {
            Load();
        }

        return Task.FromResult(isPossible);
    }, cancellationToken);

    /// <summary>
    /// Ends an unknown result: a person has counted the notes, and those that are missing went to the customer. Returns false
    /// when there is nothing to explain, or when the numbers cannot be explained by this one withdrawal.
    /// </summary>
    public async Task<bool> CountCashAsync(CancellationToken cancellationToken)
    {
        var isExplained = await ExclusivelyAsync(() =>
        {
            if (journal.State.OpenIntent is not { } intent || _isDispensing || journal.BrokenAt is not null)
            {
                return Task.FromResult(false);
            }

            var gone = journal.State.Cassettes.Plus(intent.Notes!).Minus(dispenser.Count());
            // The process may have ended while the device was taking notes back.
            var takenBack = dispenser.CountTakenBack().Minus(journal.State.TakenBack);
            if (gone.Any(note => note.Value < 0 || note.Value > intent.Notes![note.Key])
                || takenBack.Any(note => note.Value < 0 || note.Value > gone[note.Key]))
            {
                LogCountDisagrees(gone.ToString());

                return Task.FromResult(false);
            }

            SaveResult(intent, gone, takenBack);

            return Task.FromResult(true);
        }, cancellationToken);
        Wake();

        return isExplained;
    }

    private static string Hash(string code) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(code)));

    private static AtmView Empty(DeviceOptions options, AtmScreen screen) => new(screen)
    {
        Currency = options.Currency,
        QuickAmounts = [],
        Cassettes = Notes.None,
        Capacity = options.Cassettes,
    };

    private async Task<T> ExclusivelyAsync<T>(Func<Task<T>> change, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await change();
        }
        finally
        {
            Publish();
            _gate.Release();
        }
    }

    private async Task AdvanceAsync(CancellationToken cancellationToken)
    {
        if (_outcome?.Until <= clock.GetUtcNow())
        {
            _outcome = null;
        }

        if (journal.BrokenAt is { } brokenAt)
        {
            LogBroken(brokenAt);
            if (!_isBreakReported && identities.Current is { } identity)
            {
                await platform.SendJournalAsync([], DeviceJournal.SignReport(identity, brokenAt), cancellationToken);
                _isBreakReported = true;
            }

            return;
        }

        if (options.RegistrationCode is { } code && !_isCodeRefused && (identities.Current is null || journal.ReadSetting(UsedCodeSetting) != Hash(code)))
        {
            var refusal = await TryRegisterAsync(code, cancellationToken);
            // A key that the server knows is replaced in the next step. Nothing else gets better by repeating.
            _isCodeRefused = refusal is not (null or Refusals.KeyInvalid);
        }

        if (identities.Current is null)
        {
            return;
        }

        if (!_started)
        {
            await RecoverAsync(cancellationToken);
            _started = true;
        }

        if (!_isJournalChecked)
        {
            // Before anything is reported: an old copy of the journal does not know what this device has paid out since.
            await SendJournalAsync(cancellationToken);
            if (!_isJournalChecked || journal.BrokenAt is not null)
            {
                return;
            }
        }

        // The money of the previous customer comes before anything else.
        await SendResultsAsync(cancellationToken);
        await GiveBackSessionAsync(cancellationToken);
        if (journal.State.OpenClaim is { } claim)
        {
            await ContinueClaimAsync(claim, cancellationToken);
        }
        else if (_session is not null)
        {
            await FollowSessionAsync(_session, cancellationToken);
        }
        else
        {
            await SendJournalAsync(cancellationToken);
            await CheckOwnStateIfDueAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Sends what the server does not have yet. It decides alone what it has, and an entry that was sent twice does no harm.
    /// </summary>
    private async Task SendJournalAsync(CancellationToken cancellationToken)
    {
        var sent = long.TryParse(journal.ReadSetting(SentJournalSetting), CultureInfo.InvariantCulture, out var known) ? known : 0;
        while (journal.BrokenAt is null && (!_isJournalChecked || sent < journal.Last))
        {
            var count = (int)Math.Clamp(journal.Last - sent, 0, JournalBatch);
            var batch = Enumerable.Range(1, count).Select(i => journal.ReadSigned(sent + i, identities.Current!)).ToList();
            var answer = await platform.SendJournalAsync(batch, null, cancellationToken);
            if (answer.Value is { } position)
            {
                if (position.LastSequence > journal.Last)
                {
                    // Somebody has put an old copy of the journal back.
                    journal.Distrust(journal.Last + 1);
                }

                sent = position.LastSequence;
                _isJournalChecked |= sent == journal.Last;
            }
            else if (answer.Refusal == Refusals.JournalGap && sent > 0)
            {
                // The server has less than it once confirmed. From the beginning it finds the place by itself.
                sent = 0;
            }
            else if (answer.Refusal == Refusals.JournalBroken)
            {
                journal.Distrust(answer.BrokenFrom ?? 1);
                _isBreakReported = true;
            }
            else
            {
                LogJournalRefused(answer.Refusal!);

                return;
            }

            journal.SaveSetting(SentJournalSetting, sent.ToString(CultureInfo.InvariantCulture));
        }
    }

    private async Task CheckOwnStateIfDueAsync(CancellationToken cancellationToken)
    {
        if (!platform.IsReachable || _own is not { IsActive: true } || clock.GetUtcNow() - _ownCheckedAt >= StateCheckInterval)
        {
            await CheckOwnStateAsync(cancellationToken);
        }
    }

    private async Task RecoverAsync(CancellationToken cancellationToken)
    {
        if (!journal.State.Cassettes.Any())
        {
            Load();
        }

        if (journal.State.OpenIntent is { } intent)
        {
            LogUnknownResult(intent.CommandId!.Value, intent.Amount!.MinorUnits);
            Show(AtmScreen.ResultUnknown, intent, null, UnknownResultTime);
        }
        else if (journal.State.OpenClaim is null)
        {
            await RestoreSessionAsync(cancellationToken);
        }
    }

    private void Load() => journal.Append(identities.Current!, new JournalEntry { Type = EntryType.CassettesLoaded, Notes = dispenser.Load() });

    private async Task<string?> TryRegisterAsync(string code, CancellationToken cancellationToken)
    {
        if (journal.BrokenAt is not null)
        {
            return JournalBroken;
        }

        var answer = await platform.RegisterAsync(code, identities.PendingPublicKey(), cancellationToken);
        if (answer.Value is { } registered)
        {
            if (identities.Current is { } current && current.DeviceId != registered.DeviceId
                && (journal.State.IsUnfinished || journal.ReadSetting(SessionSetting) is not null))
            {
                // Also during a session: the customer may have agreed already, and the command is on its way.
                // The server takes a result only from the device that claimed the command. The key belongs to the other
                // device now, so the right code will need a new one.
                identities.DropPending();
                LogNotRegistered(UnfinishedWork);

                return UnfinishedWork;
            }

            // The server keeps one journal for each device, so another one may know something else.
            _isJournalChecked &= identities.Current?.DeviceId == registered.DeviceId;
            var next = identities.ReadPending(registered.DeviceId);
            journal.Entrust(identities.Current, next);
            identities.Accept(next);
            journal.SaveSetting(UsedCodeSetting, Hash(code));
            LogRegistered(registered.DeviceId);
        }
        else
        {
            if (answer.Refusal == Refusals.KeyInvalid)
            {
                identities.DropPending();
            }

            LogNotRegistered(answer.Refusal!);
        }

        return answer.Refusal;
    }

    private async Task CheckOwnStateAsync(CancellationToken cancellationToken)
    {
        _own = (await platform.GetOwnStateAsync(cancellationToken)).Value ?? _own;
        _ownCheckedAt = clock.GetUtcNow();
    }

    private async Task<Answer<OpenedSession>> OpenSessionAsync(Money amount, CancellationToken cancellationToken)
    {
        var key = Guid.NewGuid().ToString();
        try
        {
            return await platform.OpenSessionAsync(amount, key, cancellationToken);
        }
        catch (PlatformUnavailableException)
        {
            // The same key, so a lost answer does not leave a second session behind.
            return await platform.OpenSessionAsync(amount, key, cancellationToken);
        }
    }

    /// <summary>
    /// Returns to the session from before a restart, or to the one that keeps the server busy. The customer may still be
    /// there. A code that nobody sees any more is cancelled.
    /// </summary>
    private async Task RestoreSessionAsync(CancellationToken cancellationToken)
    {
        if (journal.ReadSetting(SessionSetting) is not { } text
            || JsonSerializer.Deserialize<SavedSession>(text) is not { } saved
            || saved.LastClaim != journal.State.LastClaim)
        {
            return;
        }

        var state = (await platform.GetSessionAsync(saved.Id, cancellationToken)).Value;
        if (state?.Status == SessionStatus.WaitingForScan)
        {
            state = (await platform.CancelSessionAsync(saved.Id, Guid.NewGuid().ToString(), cancellationToken)).Value
                ?? (await platform.GetSessionAsync(saved.Id, cancellationToken)).Value;
        }

        if (state?.Status is SessionStatus.WaitingForConsent or SessionStatus.Authorized)
        {
            _session = new Session(saved.Id, saved.Amount, saved.LastClaim) { Status = state.Status, ExpiresAt = state.ExpiresAt };
        }
    }

    private async Task FollowSessionAsync(Session session, CancellationToken cancellationToken)
    {
        if (session is { IsCancelled: true, Status: not SessionStatus.Authorized }
            && (await platform.CancelSessionAsync(session.Id, Guid.NewGuid().ToString(), cancellationToken)).Value is not null)
        {
            EndSession();

            return;
        }

        // Too late to cancel: the state below says what happens instead.
        session.IsCancelled = false;
        var state = (await platform.GetSessionAsync(session.Id, cancellationToken)).Value ?? new SessionState(SessionStatus.Ended, null);
        if (state.Status == SessionStatus.Ended)
        {
            var nobodyScanned = session.Status == SessionStatus.WaitingForScan && session.ExpiresAt <= serverClock.Now;
            Show(nobodyScanned ? AtmScreen.CodeExpired : AtmScreen.Ended, session.Amount, null, null, ResultTime);
            EndSession();

            return;
        }

        (session.Status, session.ExpiresAt) = (state.Status, state.ExpiresAt);
        if (state.Status == SessionStatus.Authorized)
        {
            Publish();
            var pending = (await platform.GetPendingAsync(cancellationToken)).Value ?? [];
            session.AuthorizedAt ??= clock.GetUtcNow();
            var command = pending.Find(command => command.Amount == new Money(session.Amount, options.Currency));
            if (command is null)
            {
                if (clock.GetUtcNow() - session.AuthorizedAt >= CommandPatience
                    && (await platform.CancelSessionAsync(session.Id, Guid.NewGuid().ToString(), cancellationToken)).Value is not null)
                {
                    Show(AtmScreen.Ended, session.Amount, null, null, ResultTime);
                    EndSession();
                }
            }
            else
            {
                _claimedNow = command.CommandId;
                await ContinueClaimAsync(
                    journal.Append(identities.Current!, new JournalEntry
                    {
                        Type = EntryType.ClaimAttempt,
                        CommandId = command.CommandId,
                        TransactionId = command.TransactionId,
                        Amount = command.Amount,
                        AttemptKey = Guid.NewGuid().ToString(),
                        ClaimDeadline = command.ClaimDeadline,
                    }),
                    cancellationToken);
            }
        }
    }

    /// <summary>
    /// Asks for the command, always with the key from the journal. The notes come out only when the answer is quick enough
    /// for the customer to be still there. Later, or after a restart, the device reports that nothing came out.
    /// </summary>
    private async Task ContinueClaimAsync(JournalEntry claim, CancellationToken cancellationToken)
    {
        Answer<PendingCommand>? answer = null;
        try
        {
            answer = await platform.ClaimAsync(claim.CommandId!.Value, claim.AttemptKey!, cancellationToken);
        }
        finally
        {
            if ((answer is null || answer.Refusal == Refusals.Forbidden) && serverClock.Now > claim.ClaimDeadline)
            {
                GiveUp(claim);
            }
        }

        // A suspended device gets no answer about an earlier attempt, so the claim stays open.
        if (answer.Refusal == Refusals.Forbidden)
        {
            await CheckOwnStateAsync(cancellationToken);
        }
        else if (answer.Refusal is { } refusal)
        {
            if (journal.ReadSetting(SessionSetting) is { } session)
            {
                journal.SaveSetting(AbandonedSetting, session);
            }

            journal.Append(identities.Current!, claim with { Type = EntryType.ClaimRefused });
            LogClaimRefused(claim.CommandId.Value, refusal);
            GiveUp(claim);
            await GiveBackSessionAsync(cancellationToken);
        }
        else if (_claimedNow == claim.CommandId && serverClock.Now <= claim.ClaimDeadline)
        {
            await DispenseAsync(claim);
            await SendResultsAsync(cancellationToken);
        }
        else
        {
            SaveResult(claim, Notes.None);
            GiveUp(claim);
            await SendResultsAsync(cancellationToken);
        }
    }

    /// <summary>From here on nothing is cancelled. Only the end of the process can stop it, and the journal shows where.</summary>
    private async Task DispenseAsync(JournalEntry claim)
    {
        if (Planner.Plan(claim.Amount!.MinorUnits) is not { } notes)
        {
            SaveResult(claim, Notes.None);
            Show(AtmScreen.NotDispensed, claim, 0, ResultTime);
            EndSession();

            return;
        }

        var intent = journal.Append(identities.Current!, claim with { Type = EntryType.DispenseIntent, Notes = notes, AttemptKey = null });
        _isDispensing = true;
        Publish();
        try
        {
            var gone = await dispenser.DispenseAsync(notes);
            var result = SaveResult(intent, gone, await dispenser.TakeBackAsync(gone));
            var dispensed = result.Dispensed!.MinorUnits;
            Show(
                // How much of it the customer pays is for a person to decide.
                result.Retracted is not null ? AtmScreen.ResultUnknown
                : dispensed == 0 ? AtmScreen.NotDispensed : dispensed == claim.Amount.MinorUnits ? AtmScreen.Dispensed : AtmScreen.PartlyDispensed,
                claim, dispensed, ResultTime);
        }
#pragma warning disable CA1031 // Whatever went wrong in the hardware, the notes may be gone. The intent stays open.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogDispenserFailed(exception, claim.CommandId!.Value);
            Show(AtmScreen.ResultUnknown, claim, null, UnknownResultTime);
        }
        finally
        {
            _isDispensing = false;
            EndSession();
        }
    }

    private JournalEntry SaveResult(JournalEntry command, Notes dispensed, Notes? retracted = null) => journal.Append(identities.Current!, command with
    {
        Type = EntryType.DispenseResult,
        Dispensed = new Money(dispensed.Total, command.Amount!.Currency),
        Notes = dispensed,
        Retracted = retracted is { Total: > 0 } ? new Money(retracted.Total, command.Amount!.Currency) : null,
        RetractedNotes = retracted is { Total: > 0 } ? retracted : null,
        AttemptKey = null,
    });

    private async Task SendResultsAsync(CancellationToken cancellationToken)
    {
        foreach (var result in journal.State.UnsentResults)
        {
            var (bytes, signature) = journal.ReadSigned(result.Sequence, identities.Current!);
            var answer = await platform.ReportAsync(result.CommandId!.Value, bytes, signature, cancellationToken);
            if (answer.Refusal is { } refusal)
            {
                // Repeating cannot change it. The entry stays in the journal, and a person has to compare both sides.
                LogResultRefused(result.CommandId.Value, result.Sequence, refusal);
            }

            journal.SaveAnswer(result.Sequence, answer.Refusal ?? "accepted");
        }
    }

    /// <summary>The customer no longer has to wait: whatever the server answers later, no cash will come out.</summary>
    private void GiveUp(JournalEntry claim)
    {
        if (_claimedNow == claim.CommandId)
        {
            _claimedNow = null;
            Show(AtmScreen.NotDispensed, claim, 0, ResultTime);
            EndSession();
        }
    }

    /// <summary>
    /// Cancels a session whose command was refused. The platform keeps the money of the customer and refuses the next one
    /// until then.
    /// </summary>
    private async Task GiveBackSessionAsync(CancellationToken cancellationToken)
    {
        if (journal.ReadSetting(AbandonedSetting) is { } text)
        {
            var saved = JsonSerializer.Deserialize<SavedSession>(text)!;
            if ((await platform.CancelSessionAsync(saved.Id, Guid.NewGuid().ToString(), cancellationToken)).Refusal is { } refusal)
            {
                LogSessionNotCancelled(saved.Id, refusal);
            }

            journal.SaveSetting(AbandonedSetting, null);
        }
    }

    private void EndSession()
    {
        _session = null;
        _claimedNow = null;
        // An open claim may still be refused, and then the session has to be given back.
        if (journal.State.OpenClaim is null)
        {
            journal.SaveSetting(SessionSetting, null);
        }
    }

    private void Show(AtmScreen screen, JournalEntry command, long? dispensed, TimeSpan time) =>
        Show(screen, command.Amount!.MinorUnits, dispensed, command.TransactionId, time);

    private void Show(AtmScreen screen, long amount, long? dispensed, Guid? transactionId, TimeSpan time) =>
        _outcome = new Outcome(screen, amount, dispensed, transactionId, clock.GetUtcNow() + time);

    private void Publish()
    {
        Current = View();
        Changed?.Invoke();
    }

    private AtmView View()
    {
        var planner = Planner;
        var view = Empty(options, AtmScreen.OutOfService) with
        {
            OperatorName = _own?.OperatorName,
            Address = _own?.Address,
            Cassettes = journal.State.Cassettes,
        };
        if (_outcome is { } outcome)
        {
            return view with
            {
                Screen = outcome.Screen,
                Amount = outcome.Amount,
                Dispensed = outcome.Dispensed,
                TransactionId = outcome.TransactionId,
                ReturnsAt = outcome.Until,
            };
        }

        if (_session is { } session)
        {
            var screen = session.Status switch
            {
                SessionStatus.WaitingForScan => AtmScreen.ScanCode,
                SessionStatus.WaitingForConsent => AtmScreen.WaitForConsent,
                _ => AtmScreen.Dispensing,
            };

            return view with
            {
                Screen = screen,
                Amount = session.Amount,
                QrContent = screen == AtmScreen.ScanCode ? session.QrContent : null,
                ExpiresAt = session.ExpiresAt is { } expiresAt ? serverClock.ToLocal(expiresAt) : null,
                CanCancel = screen != AtmScreen.Dispensing,
                IsReconnecting = !platform.IsReachable,
            };
        }

        OutOfServiceReason? reason =
            journal.BrokenAt is not null ? OutOfServiceReason.JournalBroken
            : identities.Current is null ? OutOfServiceReason.NotRegistered
            : journal.State.OpenIntent is not null ? OutOfServiceReason.CashMustBeCounted
            : _own is null || !_isJournalChecked || !platform.IsReachable ? OutOfServiceReason.NoConnection
            : !_own.IsActive ? OutOfServiceReason.Suspended
            : journal.State is not { OpenClaim: null, UnsentResults.Count: 0 } ? OutOfServiceReason.Unfinished
            : planner.Max == 0 ? OutOfServiceReason.NoCash
            : null;

        return reason is null
            ? view with { Screen = AtmScreen.ChooseAmount, QuickAmounts = [.. options.QuickAmounts.Where(planner.IsPossible)] }
            : view with { Reason = reason };
    }

    [LoggerMessage(LogLevel.Warning, "{Reason}")]
    private partial void LogUnavailable(string reason);

    [LoggerMessage(LogLevel.Critical, "The journal was changed from entry {Sequence}. The device stays out of service")]
    private partial void LogBroken(long sequence);

    [LoggerMessage(LogLevel.Error, "The server did not take the journal: {Code}")]
    private partial void LogJournalRefused(string code);

    [LoggerMessage(LogLevel.Information, "Registered as device {DeviceId}")]
    private partial void LogRegistered(Guid deviceId);

    [LoggerMessage(LogLevel.Error, "The registration was refused: {Code}")]
    private partial void LogNotRegistered(string code);

    [LoggerMessage(LogLevel.Information, "A new session was refused: {Code}")]
    private partial void LogSessionRefused(string code);

    [LoggerMessage(LogLevel.Warning, "Command {CommandId} was not given to this device: {Code}")]
    private partial void LogClaimRefused(Guid commandId, string code);

    [LoggerMessage(LogLevel.Warning, "Session {SessionId} could not be cancelled: {Code}")]
    private partial void LogSessionNotCancelled(Guid sessionId, string code);

    [LoggerMessage(LogLevel.Critical, "The process ended while command {CommandId} for {Amount} minor units was being paid out. Count the cash")]
    private partial void LogUnknownResult(Guid commandId, long amount);

    [LoggerMessage(LogLevel.Critical, "The dispenser failed during command {CommandId}. Count the cash")]
    private partial void LogDispenserFailed(Exception exception, Guid commandId);

    [LoggerMessage(LogLevel.Error, "The counted cash does not explain the last withdrawal. Missing notes: {Notes}")]
    private partial void LogCountDisagrees(string notes);

    [LoggerMessage(LogLevel.Error, "The server refused the result of command {CommandId}, entry {Sequence}: {Code}")]
    private partial void LogResultRefused(Guid commandId, long sequence, string code);

    /// <summary>The operation on the screen. Changed only inside a step, except for the wish to cancel.</summary>
    private sealed class Session(Guid id, long amount, long lastClaim)
    {
        private volatile bool _isCancelled;

        public Guid Id => id;

        public long Amount => amount;

        public long LastClaim => lastClaim;

        public string? QrContent { get; init; }

        public DateTimeOffset? ExpiresAt { get; set; }

        public SessionStatus Status { get; set; }

        public DateTimeOffset? AuthorizedAt { get; set; }

        public bool IsCancelled
        {
            get => _isCancelled;
            set => _isCancelled = value;
        }
    }

    /// <summary>With the last claim before the session, so a session whose command was already taken is not restored.</summary>
    private sealed record SavedSession(Guid Id, long Amount, long LastClaim);

    private sealed record Outcome(AtmScreen Screen, long Amount, long? Dispensed, Guid? TransactionId, DateTimeOffset Until);
}
