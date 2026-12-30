using System.Globalization;
using System.Text.RegularExpressions;
using CashBridge.SharedKernel;
using CashBridge.Transactions.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Primitives;

namespace CashBridge.Transactions;

/// <summary>
/// The filters, the order and the page of the list for the staff. It understands only the parameters below. Anything
/// else is a mistake of the caller, so nobody gets a list that is wider than the one they asked for.
/// </summary>
internal sealed partial class TransactionListQuery
{
    private const int MaxPage = 1_000_000;
    private const int MaxPageSize = 100;

    private static readonly string[] TimeFormats =
        ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz"];

    private static readonly string[] PeriodParameters = ["from", "to"];

    private static readonly string[] ListParameters =
        [.. PeriodParameters, "status", "deviceId", "providerId", "number", "sort", "direction", "page", "pageSize"];

    private readonly List<WithdrawalStatus> _statuses = [];
    private readonly List<DeviceId> _devices = [];
    private ParticipantId? _provider;
    private DateTimeOffset? _from;
    private DateTimeOffset? _to;
    private (Guid First, Guid Last)? _ids;
    private bool _byAmount;
    private bool _ascending;
    private int _page = 1;
    private int _pageSize = 25;

    private TransactionListQuery()
    {
    }

    public static Result<TransactionListQuery> Parse(IQueryCollection parameters)
    {
        var query = new TransactionListQuery();

        return Mistake(parameters, ListParameters, query.Read) is { } name ? Invalid(name) : query;
    }

    /// <summary>Only the period, for numbers that must not depend on the other filters.</summary>
    public static Result<TransactionListQuery> ParsePeriod(IQueryCollection parameters)
    {
        var query = new TransactionListQuery();

        return Mistake(parameters, PeriodParameters, query.Read) is { } name ? Invalid(name) : query;
    }

    public IQueryable<WithdrawalTransaction> Filter(TransactionsDbContext context, DateTimeOffset now)
    {
        var found = context.Withdrawals.AsNoTracking();
        if (_ids is var (first, last))
        {
            // LINQ cannot compare identifiers. This way the database can still use the primary key.
            var range = context.Withdrawals
                .FromSql($"SELECT * FROM transactions.withdrawals WHERE id BETWEEN {first} AND {last}")
                .Select(w => w.Id);
            found = found.Where(w => range.Contains(w.Id));
        }

        if (_statuses.Count > 0)
        {
            // The same rule as in WithdrawalTransaction.StatusAt: a late consent is refused before anybody saves the expiration.
            var saved = _statuses.Where(status => status is not WithdrawalStatus.AwaitingAuthorization).ToList();
            var isAwaitingWanted = _statuses.Contains(WithdrawalStatus.AwaitingAuthorization);
            var isExpiredWanted = _statuses.Contains(WithdrawalStatus.Expired);
            found = found.Where(w => saved.Contains(w.Status)
                || (w.Status == WithdrawalStatus.AwaitingAuthorization
                    && ((isAwaitingWanted && w.ExpiresAt > now) || (isExpiredWanted && w.ExpiresAt <= now))));
        }

        if (_devices.Count > 0)
        {
            found = found.Where(w => _devices.Contains(w.DeviceId));
        }

        if (_provider is { } provider)
        {
            found = found.Where(w => w.ProviderId == provider);
        }

        if (_from is { } from)
        {
            found = found.Where(w => w.CreatedAt >= from);
        }

        if (_to is { } to)
        {
            found = found.Where(w => w.CreatedAt < to);
        }

        return found;
    }

    /// <summary>The identifier decides between equal values, so a transaction is never on two pages or on none.</summary>
    public IQueryable<WithdrawalTransaction> Page(IQueryable<WithdrawalTransaction> found)
    {
        var ordered = (_byAmount, _ascending) switch
        {
            // Amounts in different currencies cannot be compared.
            (true, true) => found.OrderBy(w => w.Amount.Currency).ThenBy(w => w.Amount.MinorUnits).ThenBy(w => w.Id),
            (true, false) => found.OrderBy(w => w.Amount.Currency).ThenByDescending(w => w.Amount.MinorUnits).ThenByDescending(w => w.Id),
            (false, true) => found.OrderBy(w => w.CreatedAt).ThenBy(w => w.Id),
            (false, false) => found.OrderByDescending(w => w.CreatedAt).ThenByDescending(w => w.Id),
        };

        return ordered.Skip((_page - 1) * _pageSize).Take(_pageSize);
    }

    /// <summary>The name of the first wrong parameter. A name that is not known stays out of the answer.</summary>
    private static string? Mistake(IQueryCollection parameters, string[] known, Func<string, StringValues, bool> read)
    {
        // The names are compared exactly, although the collection itself ignores the case.
        if (parameters.Keys.Any(name => !known.Contains(name, StringComparer.Ordinal)))
        {
            return "";
        }

        return known.FirstOrDefault(name => parameters.TryGetValue(name, out var values) && !read(name, values));
    }

    private static Error Invalid(string name) => new(
        "invalid_request", name == "" ? "The request has an unknown parameter." : $"The parameter {name} is not valid.");

    private bool Read(string name, StringValues values)
    {
        if (name is "status")
        {
            return values.All(ReadStatus);
        }

        if (name is "deviceId")
        {
            return values.All(value => ReadId(value, id => _devices.Add(new DeviceId(id))));
        }

        if (values is not [{ } text])
        {
            return false;
        }

        switch (name)
        {
            case "from":
                return ReadTime(text, out _from);
            case "to":
                return ReadTime(text, out _to) && !(_from >= _to);
            case "providerId":
                return ReadId(text, id => _provider = new ParticipantId(id));
            case "number":
                return ReadNumber(text);
            case "sort":
                _byAmount = text is "amount";
                return text is "amount" or "createdAt";
            case "direction":
                _ascending = text is "asc";
                return text is "asc" or "desc";
            case "page":
                return ReadCount(text, MaxPage, out _page);
            case "pageSize":
                return ReadCount(text, MaxPageSize, out _pageSize);
            default:
                return false;
        }
    }

    private static bool ReadId(string? text, Action<Guid> use)
    {
        var isValid = Guid.TryParseExact(text, "D", out var id);
        if (isValid)
        {
            use(id);
        }

        return isValid;
    }

    private static bool ReadTime(string text, out DateTimeOffset? time)
    {
        var isValid = DateTimeOffset.TryParseExact(
            text, TimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var value);
        time = value;

        return isValid;
    }

    private static bool ReadCount(string text, int max, out int count) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out count) && count >= 1 && count <= max;

    private bool ReadStatus(string? text)
    {
        // Enum.TryParse alone would also accept numbers and lists.
        if (!Enum.GetNames<WithdrawalStatus>().Contains(text, StringComparer.Ordinal))
        {
            return false;
        }

        _statuses.Add(Enum.Parse<WithdrawalStatus>(text!));

        return true;
    }

    /// <summary>The whole identifier, or its beginning as the device and the bank show it.</summary>
    private bool ReadNumber(string text)
    {
        if (ShortNumber().IsMatch(text))
        {
            _ids = (Guid.Parse($"{text}-0000-0000-000000000000"), Guid.Parse($"{text}-ffff-ffff-ffffffffffff"));

            return true;
        }

        return ReadId(text, id => _ids = (id, id));
    }

    [GeneratedRegex(@"\A[0-9a-fA-F]{8}-[0-9a-fA-F]{4}\z")]
    private static partial Regex ShortNumber();
}
