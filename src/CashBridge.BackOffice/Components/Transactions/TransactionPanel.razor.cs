using CashBridge.BackOffice.Platform;
using CashBridge.BackOffice.Transactions;
using CashBridge.Ui;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace CashBridge.BackOffice.Components.Transactions;

/// <content>One transaction: where its money is, what happened to it, and its data.</content>
public sealed partial class TransactionPanel
{
    // The API did not give a name yet. It never looks like a value.
    private const string Unknown = "\u2013";

    private ElementReference _heading;
    private Guid _shownId;
    private bool _isLive;
    private bool _needsFocus;
    private CancellationTokenSource? _loading;
    private TransactionDetails? _details;
    private IReadOnlyList<TransactionTimelineEntry> _history = [];
    private DateTimeOffset _loadedAt;
    private DateTimeOffset? _staleSince;
    private Guid? _caseId;
    private bool _isMissing;
    private bool _hasFailed;
    private bool _isCopied;

    [Inject]
    private TimeProvider Clock { get; set; } = default!;

    [Parameter, EditorRequired]
    public Guid Id { get; set; }

    [Parameter, EditorRequired]
    public EventCallback OnClose { get; set; }

    /// <summary>Null until the names are loaded.</summary>
    [Parameter, EditorRequired]
    public NameDirectory? Names { get; set; }

    public void Dispose()
    {
        _loading?.Cancel();
        _loading?.Dispose();
        _loading = null;
    }

    protected override async Task OnParametersSetAsync()
    {
        if (_shownId == Id)
        {
            // The names may have come after the transaction.
            DescribeHistory();

            return;
        }

        _shownId = Id;
        (_details, _caseId, _staleSince, _isMissing, _hasFailed, _isCopied, _needsFocus) = (null, null, null, false, false, false, true);
        if (_isLive)
        {
            await LoadAsync();
        }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_needsFocus)
        {
            _needsFocus = false;
            await _heading.FocusAsync();
        }

        // Only a live screen loads, so nothing is loaded twice.
        if (firstRender)
        {
            _isLive = true;
            await LoadAsync();
        }
    }

    private async Task LoadAsync()
    {
        _loading?.Cancel();
        _loading?.Dispose();
        _loading = new CancellationTokenSource();
        var cancellationToken = _loading.Token;

        try
        {
            var now = Clock.GetUtcNow();
            var details = await Api.FindTransactionAsync(Id, cancellationToken);
            var caseId = details?.Status == TransactionStatus.ReconciliationRequired ? await FindCaseAsync(cancellationToken) : null;
            cancellationToken.ThrowIfCancellationRequested();
            (_details, _caseId, _isMissing, _hasFailed, _loadedAt, _staleSince) = (details, caseId, details is null, false, now, null);
            DescribeHistory();
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            // Another transaction was opened, or the panel was closed.
            return;
        }
        catch (AdminApiException)
        {
            // Old data stay, but they say how old they are.
            _hasFailed = true;
            _staleSince = _details is null ? null : _loadedAt;
        }

        StateHasChanged();
    }

    /// <summary>The API does not look for a case by its transaction. The link is an extra, so a long queue may leave it out.</summary>
    private async Task<Guid?> FindCaseAsync(CancellationToken cancellationToken)
    {
        try
        {
            return (await Api.GetCasesAsync(closed: false, page: 1, pageSize: 100, cancellationToken))
                .Items.FirstOrDefault(found => found.TransactionId == Id)?.Id;
        }
        catch (AdminApiException)
        {
            return _caseId;
        }
    }

    private void DescribeHistory() => _history = _details is null ? [] :
    [
        .. _details.History.Reverse().Select(entry => new TransactionTimelineEntry(entry.To, entry.OccurredAt, TransactionEvents.NameOf(entry, Texts), TransactionEvents.DetailOf(entry, Texts, Names))),
        // The history begins with the first change, so the start comes from the transaction. The application of the bank starts it.
        new(TransactionStatus.AwaitingAuthorization, _details.CreatedAt, Texts["Event_started"], Names?.ParticipantName(_details.ProviderId)),
    ];

    private static IEnumerable<(string Name, string Icon, MoneyPlace Place)> Places(TransactionDetails details)
    {
        var trail = MoneyTrail.Of(details.Status, details.Amount, details.DispensedAmount);
        yield return ("Money_Held", "lock", trail.Held);
        yield return ("Money_PaidOut", "local_atm", trail.PaidOut);
        if (details.RetractedAmount is { MinorUnits: > 0 } retracted)
        {
            yield return ("Money_Retracted", "undo", new MoneyPlace(retracted));
        }

        yield return ("Money_Taken", "account_balance", trail.Taken);
    }

    private static string Format(Money amount) => TransactionEvents.Format(amount);

    private async Task CopyAsync()
    {
        try
        {
            await JavaScript.InvokeVoidAsync("navigator.clipboard.writeText", Id.ToString());
            _isCopied = true;
        }
        catch (JSException)
        {
            // The browser did not allow it. The full number is also in the data below.
            _isCopied = false;
        }
    }

    private Task CloseWithEscAsync(KeyboardEventArgs args) => args.Key == "Escape" ? OnClose.InvokeAsync() : Task.CompletedTask;
}
