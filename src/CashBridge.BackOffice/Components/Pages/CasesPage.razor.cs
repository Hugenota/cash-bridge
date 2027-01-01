using CashBridge.BackOffice.Platform;
using Microsoft.AspNetCore.Components;

namespace CashBridge.BackOffice.Components.Pages;

/// <content>Everything that is chosen here is in the address, so a link and the back button work.</content>
public sealed partial class CasesPage
{
    private const int PageSize = 25;
    private const int MaxPage = 1_000_000;

    private CaseList? _page;
    private (bool IsClosed, int Number)? _shown;
    private DateTimeOffset _loadedAt;
    private DateTimeOffset? _staleSince;
    private CancellationTokenSource? _loading;
    private bool _isLive;
    private bool _isLoading = true;
    private bool _hasFailed;

    [SupplyParameterFromQuery(Name = "closed")]
    private string? ClosedText { get; set; }

    [SupplyParameterFromQuery(Name = "page")]
    private string? PageText { get; set; }

    // Texts, because a wrong value in a link must not end with an error.
    private bool IsClosed => ClosedText == "true";

    private int Number => int.TryParse(PageText, out var number) && number is >= 1 and <= MaxPage ? number : 1;

    private int LastPage => Math.Max(1, (_page!.Total + PageSize - 1) / PageSize);

    public void Dispose()
    {
        _loading?.Cancel();
        _loading?.Dispose();
        _loading = null;
    }

    protected override async Task OnParametersSetAsync()
    {
        if (_isLive && _shown != (IsClosed, Number))
        {
            _page = null;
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
    }

    private static string AddressOf(CaseItem row) => $"/cases/{row.Id}";

    private static string AddressOf(bool isClosed, int number) => (isClosed, number) switch
    {
        (false, 1) => "/cases",
        (false, _) => $"/cases?page={number}",
        (true, 1) => "/cases?closed=true",
        (true, _) => $"/cases?closed=true&page={number}",
    };

    private void GoTo(int number) => Navigation.NavigateTo(AddressOf(IsClosed, number));

    private Task RefreshAsync() => _isLoading ? Task.CompletedTask : LoadAsync(isRefresh: true);

    /// <param name="isRefresh">Nobody asked for it, so a failure leaves the rows and only says how old they are.</param>
    private async Task LoadAsync(bool isRefresh = false)
    {
        _loading?.Cancel();
        _loading?.Dispose();
        _loading = new CancellationTokenSource();
        var cancellationToken = _loading.Token;
        _shown = (IsClosed, Number);
        _isLoading = true;
        _hasFailed = _hasFailed && isRefresh;
        StateHasChanged();

        try
        {
            var now = Clock.GetUtcNow();
            var page = await Api.GetCasesAsync(IsClosed, Number, PageSize, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            (_page, _loadedAt, _staleSince, _hasFailed) = (page, now, null, false);
            if (!IsClosed)
            {
                Cases.Set(page.Total);
            }
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            // A newer load has taken over, or the page was closed.
            return;
        }
        catch (AdminApiException)
        {
            _staleSince = _page is null ? null : _loadedAt;
            _hasFailed = _page is null;
        }

        _isLoading = false;
        if (_page is { Items.Count: 0, Total: > 0 })
        {
            // Cases have left the last page since the link was made.
            Navigation.NavigateTo(AddressOf(IsClosed, LastPage), replace: true);
        }

        StateHasChanged();
    }
}
