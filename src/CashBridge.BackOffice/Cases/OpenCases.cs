using CashBridge.BackOffice.Platform;

namespace CashBridge.BackOffice.Cases;

/// <summary>The number next to "Cases" in the navigation. One for every open screen.</summary>
internal sealed class OpenCases(AdminApi api)
{
    public event Action? Changed;

    /// <summary>Null until the API has told it.</summary>
    public int? Count { get; private set; }

    public void Set(int count)
    {
        if (Count != count)
        {
            Count = count;
            Changed?.Invoke();
        }
    }

    /// <summary>The number is an extra, so without an answer the last one stays.</summary>
    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        try
        {
            Set((await api.GetCasesAsync(closed: false, page: 1, pageSize: 1, cancellationToken)).Total);
        }
        catch (AdminApiException)
        {
        }
    }
}
