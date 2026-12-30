using CashBridge.BackOffice.Cases;
using CashBridge.BackOffice.Platform;
using CashBridge.BackOffice.Transactions;
using CashBridge.Ui;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Radzen.Blazor;

namespace CashBridge.BackOffice.Components.Pages;

/// <content>
/// First the evidence, then the decision. The API checks the role, the second person and the version. This page only hides
/// what the API would refuse, and never changes the evidence under somebody who is about to decide.
/// </content>
public sealed partial class CasePage
{
    private static readonly TimeSpan UsualTime = TimeSpan.FromSeconds(10);

    /// <summary>The bank may be out of order for hours. Nobody watches the page that long, so it asks less often.</summary>
    private static readonly TimeSpan WatchedTime = TimeSpan.FromMinutes(10);

    private ElementReference _decisionHeading;
    private RadzenButton? _showNewer;
    private Guid _shownId;
    private string? _employeeId;
    private bool _isLive;
    private bool _needsFocus;
    private CancellationTokenSource? _loading;
    private CaseDetails? _case;
    private TransactionDetails? _transaction;
    private NameDirectory? _names;
    private IReadOnlyList<TransactionTimelineEntry> _history = [];
    private (CaseDetails Case, TransactionDetails Transaction, NameDirectory Names)? _newer;
    private string? _change;
    private DecisionDraft _draft = new();
    private CaseStep? _unanswered;
    private string? _problem;
    private string? _announcement;
    private DateTimeOffset _loadedAt;
    private DateTimeOffset? _staleSince;
    private DateTimeOffset? _underwaySince;
    private bool _isRefused;
    private bool _isSending;
    private bool _isMissing;
    private bool _hasFailed;

    [Parameter]
    public Guid Id { get; set; }

    [CascadingParameter]
    private Task<AuthenticationState>? User { get; set; }

    private bool CanDecide { get; set; }

    private string Title => _case is null ? Texts["Case_Untitled"] : Texts["Case_Title", TransactionNumbers.Shorten(_case.TransactionId)];

    private bool IsSlow => _underwaySince is { } since && Clock.GetUtcNow() - since >= UsualTime;

    /// <summary>A decision is usually carried out within a second, and the bank answers soon after, so then the page looks often.</summary>
    private TimeSpan Period => TimeSpan.FromSeconds(
        _underwaySince is not { } since ? 10 : !IsSlow ? 1 : Clock.GetUtcNow() - since < WatchedTime ? 5 : 60);

    public void Dispose()
    {
        _loading?.Cancel();
        _loading?.Dispose();
        _loading = null;
    }

    protected override async Task OnParametersSetAsync()
    {
        if (User is not null)
        {
            var user = (await User).User;
            (_employeeId, CanDecide) = (user.FindFirst("sub")?.Value, user.FindFirst("role")?.Value == "Operations");
        }

        if (_shownId == Id)
        {
            return;
        }

        _shownId = Id;
        (_case, _transaction, _newer, _unanswered, _problem, _announcement, _staleSince, _underwaySince) = (null, null, null, null, null, null, null, null);
        (_draft, _isMissing, _hasFailed) = (new DecisionDraft(), false, false);
        if (_isLive)
        {
            await LoadAsync();
        }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        // Only a live screen loads, so nothing is loaded twice.
        if (firstRender)
        {
            _isLive = true;
            await LoadAsync();
        }

        if (_needsFocus)
        {
            _needsFocus = false;
            await (_newer is not null && _showNewer is not null ? _showNewer.Element : _decisionHeading).FocusAsync();
        }
    }

    private static Proposal? CurrentProposal(CaseDetails details) => details.Status switch
    {
        CaseStatus.Proposed => details.Proposals.LastOrDefault(proposal => proposal.Status == ProposalStatus.Waiting),
        CaseStatus.Approved => details.Proposals.LastOrDefault(proposal => proposal.Status == ProposalStatus.Approved),
        CaseStatus.Closed => details.Proposals.FirstOrDefault(proposal => proposal.Id == details.DecisionId),
        _ => null,
    };

    /// <summary>Somebody approved the last proposal, and still it came to nothing.</summary>
    private static bool IsNotCarriedOut(CaseDetails details) =>
        details.Status == CaseStatus.Open && details.Proposals is [.., { Status: ProposalStatus.Outdated, EndedById: not null }];

    /// <summary>The transaction has ended before, so a decision cannot move funds any more.</summary>
    private static bool IsFinished(CaseDetails details) =>
        details is { Status: CaseStatus.Open, AllowedDecisions: [DecisionKind.SettledOutside] };

    /// <summary>
    /// The case is closed when the bank gets the order, so its answer comes later, and it may be a refusal. A withdrawal
    /// settled outside the system never gets one.
    /// </summary>
    private static bool AwaitsBank(CaseDetails details, TransactionDetails transaction) =>
        details is { Status: CaseStatus.Closed, Bank.Captured: null } && transaction.Status != TransactionStatus.SettledManually;

    private string DecisionTitle(CaseDetails details) => Texts[details.Status switch
    {
        CaseStatus.Open when CanDecide && IsFinished(details) => "Title_SettleOutside",
        CaseStatus.Open => CanDecide ? "Form_Title" : "Title_AwaitsDecision",
        CaseStatus.Proposed => CanDecide && CurrentProposal(details)?.AuthorId != _employeeId ? "Title_Judge" : "Title_AwaitsApproval",
        CaseStatus.Approved => "Title_Approved",
        _ => details.DecisionId is null ? "Title_ClosedBySystem" : "Title_CarriedOut",
    }];

    private string ResultText(CaseDetails details) => details.Platform.Dispensed is { MinorUnits: 0 }
        ? Texts.Decision(DecisionKind.NothingDispensed, null)
        : Texts.Decision(DecisionKind.CashDispensed, details.Platform.Dispensed);

    private Task ProposeAsync() => SendAsync("propose", new ProposalBody(
        _case!.Version,
        _draft.Kind!.Value,
        _draft.Kind == DecisionKind.CashDispensed ? _draft.AmountUpTo(_case.Amount) : null,
        _draft.Justification!.Trim()));

    private Task TakeBackAsync() => SendAsync("take-back", new VersionBody(_case!.Version));

    private Task ApproveAsync() => SendAsync("approve", new VersionBody(_case!.Version));

    private Task RejectAsync(string reason) => SendAsync("reject", new RejectionBody(_case!.Version, reason.Trim()));

    private async Task SendAsync(string name, object body)
    {
        // The second click of a double one comes before the button is disabled in the browser.
        if (_isSending)
        {
            return;
        }

        (_isSending, _problem) = (true, null);
        // The answer to the same step was lost, so the same key makes sure that it counts once.
        var step = _unanswered is { } last && last.Name == name && last.Body.Equals(body) ? last : new CaseStep(name, body, Guid.NewGuid());
        try
        {
            _unanswered = step;
            var answer = await Api.ChangeCaseAsync(Id, step, CancellationToken.None);
            if (answer.Refusal != "idempotency_request_in_progress")
            {
                _unanswered = null;
            }

            if (answer.Case is not null)
            {
                _draft = new DecisionDraft();
                // The case is applied together with the history of its transaction.
                await LoadAsync(isOwnStep: true);
            }
            else if (answer.Refusal == "case_changed")
            {
                await LoadAsync(isOwnStep: false, isRefused: true);
            }
            else
            {
                _problem = Texts[$"Refusal_{answer.Refusal}"] is { ResourceNotFound: false } text ? text : Texts["Refusal_Other"];
            }
        }
        catch (AdminApiException)
        {
            _problem = Texts["Step_Unanswered"];
        }

        _isSending = false;
        // A disabled button loses the focus, so it has to go on somewhere after every step.
        _needsFocus = true;
        StateHasChanged();
    }

    // A step brings its own answer, and an older one must not replace it. A closed case changes only until the bank answers.
    private Task RefreshAsync() =>
        _isSending || (_case?.Status == CaseStatus.Closed && _underwaySince is null) ? Task.CompletedTask : LoadAsync();

    private Task LoadAsync() => LoadAsync(isOwnStep: false);

    private async Task LoadAsync(bool isOwnStep, bool isRefused = false)
    {
        _loading?.Cancel();
        _loading?.Dispose();
        _loading = new CancellationTokenSource();
        var cancellationToken = _loading.Token;

        try
        {
            var now = Clock.GetUtcNow();
            var names = _names ?? await NameDirectory.LoadAsync(Api, cancellationToken);
            var details = await Api.FindCaseAsync(Id, cancellationToken);
            var transaction = details is null ? null : await Api.FindTransactionAsync(details.TransactionId, cancellationToken);
            if (transaction is not null && !names.Knows(transaction))
            {
                names = await NameDirectory.LoadAsync(Api, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            (_isMissing, _hasFailed, _loadedAt, _staleSince) = (transaction is null, false, now, null);
            if (details is not null && transaction is not null)
            {
                Take(details, transaction, names, isOwnStep, isRefused);
            }
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            // Another case was opened, or the page was closed.
            return;
        }
        catch (AdminApiException)
        {
            // Old data stay, but they say how old they are.
            _hasFailed = true;
            _staleSince = _case is null ? null : _loadedAt;
            if (isOwnStep || isRefused)
            {
                // Without the new state nobody can go on from the old one.
                _problem = Texts[isOwnStep ? "Step_SavedNotLoaded" : "Step_Changed"];
            }
        }

        StateHasChanged();
    }

    private void Take(CaseDetails details, TransactionDetails transaction, NameDirectory names, bool isOwnStep, bool isRefused)
    {
        var isChanged = _case is not null && (isRefused || details.Version != _case.Version);
        if (!isOwnStep && isChanged && IsDeciding(_case!) && !IsOwnWork(details))
        {
            _newer = (details, transaction, names);
            _isRefused |= isRefused;
            _change = DescribeChange(_case!, details);

            return;
        }

        if (isOwnStep || (_case?.Status == CaseStatus.Approved && details.Status != CaseStatus.Approved))
        {
            _announcement = Texts[$"CaseStatus_{details.Status}"];
        }

        Show(details, transaction, names);
    }

    private void Show(CaseDetails details, TransactionDetails transaction, NameDirectory names)
    {
        var isMoved = _case?.Status != details.Status;
        (_case, _transaction, _names, _newer) = (details, transaction, names, null);
        _isRefused = false;
        _history = CaseHistory.Describe(details, transaction, names, Texts);
        _underwaySince = details.Status == CaseStatus.Approved || AwaitsBank(details, transaction) ? _underwaySince ?? Clock.GetUtcNow() : null;
        if (isMoved)
        {
            _ = RefreshCountAsync();
        }
    }

    private void ShowNewer()
    {
        if (_newer is { } newer)
        {
            _draft.ForgetChoice();
            (_problem, _unanswered, _needsFocus) = (null, null, true);
            Show(newer.Case, newer.Transaction, newer.Names);
        }
    }

    private async Task RefreshCountAsync()
    {
        if (_loading is { } loading)
        {
            try
            {
                await Cases.RefreshAsync(loading.Token);
            }
            catch (OperationCanceledException)
            {
                // The next load asks again.
            }
        }
    }

    private bool IsDeciding(CaseDetails details) => CanDecide && details.Status switch
    {
        CaseStatus.Open => true,
        CaseStatus.Proposed => CurrentProposal(details)?.AuthorId != _employeeId,
        _ => false,
    };

    /// <summary>The answer to a step was lost, but the step was saved.</summary>
    private bool IsOwnWork(CaseDetails details) => _unanswered is not null
        && details.Proposals is [.., var last]
        && (last.EndedById ?? last.AuthorId) == _employeeId;

    private string DescribeChange(CaseDetails old, CaseDetails details) => details switch
    {
        { Status: CaseStatus.Closed } => Texts["Change_Closed"],
        _ when details.Evidence.Count > old.Evidence.Count => Texts[
            details.Evidence[^1].Reason == CaseEvidence.JournalBroken ? "Change_JournalBroken" : "Change_Result"],
        { Status: CaseStatus.Proposed, Proposals: [.., var last] } => Texts["Change_Proposed", last.AuthorName],
        { Proposals: [.., { EndedByName: { } person }] } => Texts["Change_Ended", person],
        _ => Texts["Change_Transaction"],
    };

    private sealed record VersionBody(string Version);

    private sealed record RejectionBody(string Version, string Reason);

    private sealed record ProposalBody(string Version, DecisionKind Decision, Money? Dispensed, string Justification);
}
