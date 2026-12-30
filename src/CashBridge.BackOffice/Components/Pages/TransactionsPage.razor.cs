using System.Globalization;
using CashBridge.BackOffice.Platform;
using CashBridge.BackOffice.Transactions;
using CashBridge.Ui;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Radzen;

namespace CashBridge.BackOffice.Components.Pages;

/// <content>The address of the page decides what is shown, so every choice only changes the address.</content>
public sealed partial class TransactionsPage
{
    private const string Path = "/transactions";

    private static readonly TimeSpan RefreshPeriod = TimeSpan.FromSeconds(10);

    // Without "unsorted", which the list never is.
    private static readonly SortOrder?[] Orders = [SortOrder.Descending, SortOrder.Ascending];

    private static readonly (StatusGroup Group, string Icon, ResultTone Tone)[] Tiles =
    [
        (StatusGroup.All, "receipt_long", ResultTone.Closed),
        (StatusGroup.Attention, "help", ResultTone.Attention),
        (StatusGroup.InProgress, "schedule", ResultTone.Info),
        (StatusGroup.Completed, "check_circle", ResultTone.Success),
        (StatusGroup.NoPayout, "do_not_disturb_on", ResultTone.Closed),
    ];

    private readonly Dictionary<Guid, ElementReference> _links = [];
    private TransactionFilter _filter = new();
    private NameDirectory? _names;
    private TransactionPage? _page;
    private TransactionCounts? _counts;
    private DateTimeOffset _loadedAt;
    private DateTimeOffset? _staleSince;
    private CancellationTokenSource? _loading;
    private bool _isLoading = true;
    private bool _hasFailed;
    private string? _announcement;
    private Guid? _focusNext;

    [Parameter]
    public Guid? Id { get; set; }

    private IList<TransactionItem> SelectedRows => [.. _page!.Items.Where(row => row.Id == Id)];

    private int FirstRow => ((_filter.Page - 1) * TransactionFilter.PageSize) + 1;

    private int LastPage => Math.Max(1, (_page!.Total + TransactionFilter.PageSize - 1) / TransactionFilter.PageSize);

    public void Dispose()
    {
        Navigation.LocationChanged -= OnLocationChanged;
        _loading?.Cancel();
        _loading?.Dispose();
        _loading = null;
    }

    protected override void OnInitialized()
    {
        _filter = ReadAddress();
        Navigation.LocationChanged += OnLocationChanged;
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        // Runs only on a live screen, so the first response of the server does not wait for the API and nothing is loaded twice.
        if (firstRender)
        {
            await LoadAsync();
        }

        if (_focusNext is { } id && Id is null)
        {
            _focusNext = null;
            if (_links.TryGetValue(id, out var link) && _page?.Items.Any(row => row.Id == id) == true)
            {
                await link.FocusAsync();
            }
        }
    }

    private TransactionFilter ReadAddress() => TransactionFilter.Parse(new Uri(Navigation.Uri).Query);

    private string AddressOf(Guid id) => $"{Path}/{id}{_filter.ToQuery()}";

    private void Open(Guid id) => Navigation.NavigateTo(AddressOf(id));

    private void Close()
    {
        _focusNext = Id;
        Navigation.NavigateTo(Path + _filter.ToQuery());
    }

    /// <summary>The open transaction may not be on the new list, so it is closed.</summary>
    private void Show(TransactionFilter filter) => Navigation.NavigateTo(Path + filter.ToQuery());

    private void ChangeSort(DataGridColumnSortEventArgs<TransactionItem> args) => Show(_filter with
    {
        ByAmount = args.Column?.Property == nameof(TransactionItem.Amount),
        Ascending = args.SortOrder == SortOrder.Ascending,
        Page = 1,
    });

    private SortOrder? OrderOf(bool byAmount) =>
        _filter.ByAmount != byAmount ? null : _filter.Ascending ? SortOrder.Ascending : SortOrder.Descending;

    private int? CountOf(StatusGroup group) => _counts?.Counts
        .Where(count => group == StatusGroup.All
            || (Enum.TryParse<TransactionStatus>(count.Key, out var status) && StatusGroups.Of(status) == group))
        .Sum(count => count.Value);

    private void OnLocationChanged(object? sender, LocationChangedEventArgs args) => _ = InvokeAsync(async () =>
    {
        // Another page begins to open. This one is about to be removed.
        if (!new Uri(args.Location).AbsolutePath.StartsWith(Path, StringComparison.Ordinal))
        {
            return;
        }

        var filter = ReadAddress();
        if (filter != _filter)
        {
            _filter = filter;
            await LoadAsync();
            if (_page is not null && !_hasFailed)
            {
                _announcement = CountText(_page.Total);
            }
        }

        StateHasChanged();
    });

    private async Task RefreshAsync()
    {
        // On a further page rows would move while somebody reads them.
        if (!_isLoading && _filter.Page == 1)
        {
            await LoadAsync(isRefresh: true);
        }
    }

    /// <param name="isRefresh">Nobody asked for it, so a failure leaves the rows and only says how old they are.</param>
    private async Task LoadAsync(bool isRefresh = false)
    {
        _loading?.Cancel();
        _loading?.Dispose();
        _loading = new CancellationTokenSource();
        var cancellationToken = _loading.Token;
        _isLoading = true;
        _hasFailed = _hasFailed && isRefresh;
        StateHasChanged();

        try
        {
            var now = Clock.GetUtcNow();
            var counts = CountAsync(_filter.ToPeriodQuery(now), cancellationToken);
            var names = _names ?? await NameDirectory.LoadAsync(Api, cancellationToken);
            var page = await FindAsync(names, now, cancellationToken);
            if (!page.Items.All(names.Knows))
            {
                // Somebody has just added an ATM or a bank.
                names = await NameDirectory.LoadAsync(Api, cancellationToken);
            }

            var found = await counts;
            cancellationToken.ThrowIfCancellationRequested();
            (_names, _page, _counts, _loadedAt, _staleSince, _hasFailed) = (names, page, found, now, null, false);
        }
        catch (AdminApiException) when (!cancellationToken.IsCancellationRequested)
        {
            if (isRefresh && _page is not null && !_hasFailed)
            {
                _staleSince = _loadedAt;
            }
            else
            {
                (_page, _counts, _staleSince, _hasFailed) = (null, null, null, true);
            }
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            // A newer load has taken over, or the page was closed.
            return;
        }

        _isLoading = false;
        if (_page is { Items.Count: 0, Total: > 0 })
        {
            // Rows have left the last page since the link was made.
            Navigation.NavigateTo(Path + (_filter with { Page = LastPage }).ToQuery(), replace: true);
        }

        StateHasChanged();
    }

    private async Task<TransactionPage> FindAsync(NameDirectory names, DateTimeOffset now, CancellationToken cancellationToken)
    {
        IReadOnlyList<Guid>? atms = _filter switch
        {
            { AtmId: { } atm } => [atm],
            { OperatorId: { } owner } => [.. names.AtmsOf(owner).Select(atm => atm.Id)],
            _ => null,
        };

        // The API would refuse half of a number. An empty list of ATMs would mean all of them.
        return !_filter.IsNumberValid || atms is { Count: 0 }
            ? new TransactionPage([], 0)
            : await Api.GetTransactionsAsync(_filter.ToApiQuery(now, atms), cancellationToken);
    }

    /// <summary>The numbers are an extra. Without them the tiles are still filters.</summary>
    private async Task<TransactionCounts?> CountAsync(string query, CancellationToken cancellationToken)
    {
        try
        {
            return await Api.CountTransactionsAsync(query, cancellationToken);
        }
        catch (Exception exception) when (exception is AdminApiException or OperationCanceledException)
        {
            return null;
        }
    }

    private string CountText(int count) =>
        Texts[count == 1 ? "Count_One" : "Count_Many", count.ToString("N0", CultureInfo.CurrentCulture)];
}
