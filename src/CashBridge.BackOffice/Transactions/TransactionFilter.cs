using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.WebUtilities;

namespace CashBridge.BackOffice.Transactions;

public enum Period
{
    Day,
    Week,
    Month,
    Custom,
}

/// <summary>
/// What the list shows. It lives in the address of the page, so links and "Back" work. Both the address and the request
/// to the API are built only from the values known here, never from text given by a component.
/// </summary>
public sealed partial record TransactionFilter
{
    public const int PageSize = 25;
    private const int LastPage = 1_000_000;
    private const string DateFormat = "yyyy-MM-dd";

    private static readonly (StatusGroup Value, string Name)[] GroupNames =
    [
        (StatusGroup.Attention, "attention"), (StatusGroup.InProgress, "in-progress"),
        (StatusGroup.Completed, "completed"), (StatusGroup.NoPayout, "no-payout"),
    ];

    private static readonly (Period Value, string Name)[] PeriodNames =
        [(Period.Week, "7d"), (Period.Month, "30d"), (Period.Custom, "custom")];

    public StatusGroup Group { get; init; }

    /// <summary>The whole number, or its beginning as shown in the list. It searches the whole history.</summary>
    public string? Number { get; init; }

    public Period Period { get; init; }

    /// <summary>The first day of a custom period, in UTC.</summary>
    public DateOnly? From { get; init; }

    /// <summary>The last day of a custom period, in UTC.</summary>
    public DateOnly? To { get; init; }

    public Guid? AtmId { get; init; }

    /// <summary>All ATMs of this operator. Never together with <see cref="AtmId"/>.</summary>
    public Guid? OperatorId { get; init; }

    public Guid? BankId { get; init; }

    public bool ByAmount { get; init; }

    public bool Ascending { get; init; }

    public int Page { get; init; } = 1;

    public bool IsNumberValid => Number is null || WholeOrShownNumber().IsMatch(Number);

    /// <summary>How many of the filters that a narrow window hides are in use.</summary>
    public int HiddenFilterCount =>
        (Period == Period.Day ? 0 : 1) + (AtmId is null && OperatorId is null ? 0 : 1) + (BankId is null ? 0 : 1);

    public static string? CleanNumber(string? typed) =>
        string.IsNullOrWhiteSpace(typed) ? null : typed.Trim().ToLowerInvariant();

    /// <summary>Anything unknown is left out, so a wrong link gives the usual list.</summary>
    public static TransactionFilter Parse(string query)
    {
        var values = QueryHelpers.ParseQuery(query);
        var period = ValueOf(PeriodNames, Read("period"));
        var (from, to) = (ReadDate("from"), ReadDate("to"));
        if (period != Period.Custom || from is null || to is null || from > to)
        {
            (period, from, to) = (period == Period.Custom ? Period.Day : period, null, null);
        }

        var atm = ReadId("atm");

        return new TransactionFilter
        {
            Group = ValueOf(GroupNames, Read("state")),
            Number = CleanNumber(Read("number")),
            Period = period,
            From = from,
            To = to,
            AtmId = atm,
            OperatorId = atm is null ? ReadId("operator") : null,
            BankId = ReadId("bank"),
            ByAmount = Read("sort") == "amount",
            Ascending = Read("order") == "asc",
            Page = int.TryParse(Read("page"), NumberStyles.None, CultureInfo.InvariantCulture, out var page) && page is > 0 and <= LastPage
                ? page
                : 1,
        };

        string? Read(string name) => values.TryGetValue(name, out var found) ? found[0] : null;

        Guid? ReadId(string name) => Guid.TryParseExact(Read(name), "D", out var id) ? id : null;

        DateOnly? ReadDate(string name) =>
            DateOnly.TryParseExact(Read(name), DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;
    }

    /// <summary>For the address of the page. The usual values are left out.</summary>
    public string ToQuery()
    {
        var query = new QueryBuilder();
        Add("state", NameOf(GroupNames, Group));
        Add("number", Number);
        Add("period", NameOf(PeriodNames, Period));
        Add("from", From?.ToString(DateFormat, CultureInfo.InvariantCulture));
        Add("to", To?.ToString(DateFormat, CultureInfo.InvariantCulture));
        Add("atm", AtmId?.ToString());
        Add("operator", OperatorId?.ToString());
        Add("bank", BankId?.ToString());
        Add("sort", ByAmount ? "amount" : null);
        Add("order", Ascending ? "asc" : null);
        Add("page", Page > 1 ? Page.ToString(CultureInfo.InvariantCulture) : null);

        return query.ToString();

        void Add(string name, string? value)
        {
            if (value is not null)
            {
                query.Add(name, value);
            }
        }
    }

    /// <param name="now">The end of the periods that are counted back.</param>
    /// <param name="deviceIds">The ATMs to look for, or null for all.</param>
    public string ToApiQuery(DateTimeOffset now, IReadOnlyList<Guid>? deviceIds)
    {
        var parameters = StatusGroups.StatusesOf(Group).Select(status => $"status={status}")
            .Concat((deviceIds ?? []).Select(id => $"deviceId={id}"))
            .Concat(Number is null ? PeriodParameters(now) : [$"number={Uri.EscapeDataString(Number)}"]);
        if (BankId is { } bank)
        {
            parameters = parameters.Append($"providerId={bank}");
        }

        return "?" + string.Join('&', parameters.Concat(
        [
            $"sort={(ByAmount ? "amount" : "createdAt")}",
            $"direction={(Ascending ? "asc" : "desc")}",
            string.Create(CultureInfo.InvariantCulture, $"page={Page}"),
            $"pageSize={PageSize}",
        ]));
    }

    /// <summary>For the numbers on the tiles.</summary>
    public string ToPeriodQuery(DateTimeOffset now) => "?" + string.Join('&', PeriodParameters(now));

    private IEnumerable<string> PeriodParameters(DateTimeOffset now) => Period switch
    {
        Period.Week => [FromTime(now.AddDays(-7))],
        Period.Month => [FromTime(now.AddDays(-30))],
        // The calendar ends here, so there is nothing to leave out.
        Period.Custom when To == DateOnly.MaxValue => [FromTime(StartOf(From!.Value))],
        Period.Custom => [FromTime(StartOf(From!.Value)), $"to={Format(StartOf(To!.Value.AddDays(1)))}"],
        _ => [FromTime(now.AddDays(-1))],
    };

    private static string FromTime(DateTimeOffset time) => $"from={Format(time)}";

    private static DateTimeOffset StartOf(DateOnly day) => new(day, TimeOnly.MinValue, TimeSpan.Zero);

    private static string Format(DateTimeOffset time) =>
        time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static T ValueOf<T>((T Value, string Name)[] names, string? name) => names.FirstOrDefault(pair => pair.Name == name).Value;

    private static string? NameOf<T>((T Value, string Name)[] names, T value) =>
        names.FirstOrDefault(pair => EqualityComparer<T>.Default.Equals(pair.Value, value)).Name;

    [GeneratedRegex("^[0-9a-f]{8}-[0-9a-f]{4}(-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})?$")]
    private static partial Regex WholeOrShownNumber();
}
