using CashBridge.Simulators.Provider.Bank;
using CashBridge.Simulators.Provider.Platform;
using Microsoft.EntityFrameworkCore;

namespace CashBridge.Simulators.Provider.Customers;

/// <summary>Everything the customer's screen needs. Safe to use from many screens at once.</summary>
internal sealed class PaymentService(
    IDbContextFactory<BankDbContext> contexts, PartnerApiClient cashBridge, PlatformOptions platform, TimeProvider clock)
{
    public async Task<IReadOnlyList<AccountView>> GetAccountsAsync(CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var now = clock.GetUtcNow();
        // One statement, so the balance and the holds come from the same moment.
        var accounts = await db.Accounts
            .OrderBy(account => account.Id)
            .Select(account => new
            {
                account.Id,
                account.Name,
                account.Currency,
                account.Balance,
                Holds = db.Holds
                    .Where(hold => hold.AccountId == account.Id && hold.Status == HoldStatus.Active && hold.ExpiresAt > now)
                    .OrderBy(hold => hold.Id)
                    .Select(hold => new HoldView(hold.Id, hold.Amount, hold.ExpiresAt))
                    .ToList(),
            })
            .AsSingleQuery()
            .ToListAsync(cancellationToken);

        return [.. accounts.Select(account => new AccountView(
            account.Id,
            account.Name,
            account.Currency,
            account.Balance,
            account.Balance - account.Holds.Sum(hold => hold.Amount),
            account.Holds))];
    }

    /// <summary>Newest first.</summary>
    public async Task<IReadOnlyList<PaymentView>> GetHistoryAsync(Guid accountId, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var payments = await db.Payments.AsNoTracking()
            .Include(payment => payment.Hold)
            .Where(payment => payment.AccountId == accountId)
            .OrderByDescending(payment => payment.Id)
            .Take(50)
            .ToListAsync(cancellationToken);

        return [.. payments.Select(View)];
    }

    public async Task<PaymentView?> GetPaymentAsync(Guid paymentId, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var payment = await db.Payments.AsNoTracking()
            .Include(p => p.Hold)
            .SingleOrDefaultAsync(p => p.Id == paymentId, cancellationToken);

        return payment is null ? null : View(payment);
    }

    /// <summary>Takes over the session behind a QR code. No funds are held yet.</summary>
    public async Task<PaymentOutcome> ScanAsync(Guid accountId, string qrText, CancellationToken cancellationToken)
    {
        if (QrCode.ReadToken(qrText, platform.QrPrefix) is not { } token)
        {
            return new PaymentOutcome(null, "qr_invalid");
        }

        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var customerRef = await db.Accounts
            .Where(account => account.Id == accountId)
            .Select(account => account.CustomerRef)
            .SingleAsync(cancellationToken);
        var (session, error) = await cashBridge.ClaimAsync(token, customerRef, cancellationToken);
        if (session is null)
        {
            return new PaymentOutcome(null, error);
        }

        var payment = Payment.Scanned(
            accountId,
            session.TransactionId,
            session.Amount!.MinorUnits,
            session.Amount.Currency,
            session.OperatorName!,
            session.DeviceAddress!,
            session.ExpiresAt,
            clock.GetUtcNow());
        db.Add(payment);
        await db.SaveChangesAsync(cancellationToken);

        return new PaymentOutcome(View(payment), null);
    }

    /// <summary>
    /// Checks the PIN, holds the funds and gives the consent to CashBridge. When CashBridge does not answer, the payment stays
    /// <see cref="PaymentStatus.Authorizing"/> with the funds on hold, and <see cref="SettlePendingAsync"/> finishes it.
    /// </summary>
    public async Task<PaymentOutcome> ApproveAsync(Guid paymentId, string pin, CancellationToken cancellationToken)
    {
        var (account, payment, error) = await ChangeAsync(
            paymentId, (db, account, payment) => PlaceHoldAsync(db, account, payment, pin, cancellationToken), cancellationToken);

        if (error is "wrong_pin" or "pin_locked")
        {
            return new PaymentOutcome(View(payment), error, account.PinAttemptsLeft, account.PinLockedUntil);
        }

        if (error is "insufficient_funds" or "currency_mismatch")
        {
            await cashBridge.DeclineAsync(payment.TransactionId, cancellationToken);
        }

        return error is null
            ? new PaymentOutcome(await SettleAsync(payment, cancellationToken), null)
            : new PaymentOutcome(View(payment), error);
    }

    public async Task<PaymentOutcome> DeclineAsync(Guid paymentId, CancellationToken cancellationToken)
    {
        var (_, payment, error) = await ChangeAsync(
            paymentId,
            (_, _, payment) =>
            {
                if (payment.Status != PaymentStatus.AwaitingConsent)
                {
                    return Task.FromResult<string?>("payment_closed");
                }

                payment.Decline(DeclineReason.Customer);

                return Task.FromResult<string?>(null);
            },
            cancellationToken);

        if (error is null)
        {
            // Without an answer the session simply expires at CashBridge, because no consent was ever given.
            await cashBridge.DeclineAsync(payment.TransactionId, cancellationToken);
        }

        return new PaymentOutcome(View(payment), error);
    }

    /// <summary>
    /// Repeats consents that CashBridge has not answered, the least recently checked first. Otherwise a few transactions
    /// that never get an answer would keep all the others waiting.
    /// </summary>
    public async Task SettlePendingAsync(CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var now = clock.GetUtcNow();
        var pending = await db.Payments.AsNoTracking()
            .Include(payment => payment.Hold)
            .Where(payment => payment.Status == PaymentStatus.Authorizing && payment.Hold!.ExpiresAt > now)
            .OrderBy(payment => payment.CheckedAt ?? payment.CreatedAt)
            .Take(20)
            .ToListAsync(cancellationToken);

        var ids = pending.Select(payment => payment.Id).ToList();
        await db.Payments
            .Where(payment => ids.Contains(payment.Id))
            .ExecuteUpdateAsync(update => update.SetProperty(payment => payment.CheckedAt, now), cancellationToken);

        foreach (var payment in pending)
        {
            await SettleAsync(payment, cancellationToken);
        }
    }

    /// <summary>
    /// Closes payments whose withdrawal was cancelled at the device before the customer decided. The first missing answer
    /// ends the round, because consents with funds on hold are more urgent than waiting for the next ones.
    /// </summary>
    public async Task CloseCancelledAsync(CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var now = clock.GetUtcNow();
        var waiting = await db.Payments.AsNoTracking()
            .Where(payment => payment.Status == PaymentStatus.AwaitingConsent && payment.ExpiresAt > now)
            .OrderBy(payment => payment.CheckedAt ?? payment.CreatedAt)
            .Select(payment => new { payment.Id, payment.TransactionId })
            .Take(20)
            .ToListAsync(cancellationToken);

        foreach (var asked in waiting)
        {
            await db.Payments
                .Where(payment => payment.Id == asked.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(payment => payment.CheckedAt, now), cancellationToken);
            var status = await cashBridge.GetStatusAsync(asked.TransactionId, cancellationToken);
            if (status is null)
            {
                return;
            }

            if (status == "Cancelled")
            {
                await ChangeAsync(asked.Id, (_, _, payment) => CancelAsync(payment), cancellationToken);
            }
        }

        static Task<string?> CancelAsync(Payment payment)
        {
            // The customer may have decided while CashBridge was answering.
            if (payment.Status == PaymentStatus.AwaitingConsent)
            {
                payment.Cancel();
            }

            return Task.FromResult<string?>(null);
        }
    }

    private async Task<string?> PlaceHoldAsync(
        BankDbContext db, Account account, Payment payment, string pin, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        if (payment.Status != PaymentStatus.AwaitingConsent)
        {
            return "payment_closed";
        }

        if (account.CheckPin(pin, now) is { } pinError)
        {
            return pinError;
        }

        if (payment.ExpiresAt <= now)
        {
            return "session_expired";
        }

        if (payment.Currency != account.Currency)
        {
            payment.Decline(DeclineReason.CurrencyMismatch);

            return "currency_mismatch";
        }

        if (account.Balance - await db.SumActiveHoldsAsync(account.Id, now, cancellationToken) < payment.Amount)
        {
            payment.Decline(DeclineReason.InsufficientFunds);

            return "insufficient_funds";
        }

        payment.Authorize(Hold.Place(account, payment.Amount, now));

        return null;
    }

    /// <summary>
    /// Sends the consent and releases the hold only when CashBridge says that the transaction ended without it.
    /// A missing answer never releases funds, because the device may already be paying out.
    /// </summary>
    private async Task<PaymentView> SettleAsync(Payment pending, CancellationToken cancellationToken)
    {
        var accepted = await cashBridge.AuthorizeAsync(
            pending.TransactionId, pending.Id, pending.Hold!.Id, new AmountDto(pending.Amount, pending.Currency), cancellationToken);
        var status = accepted ? "Authorized" : await cashBridge.GetStatusAsync(pending.TransactionId, cancellationToken);
        if (status is null or "AwaitingAuthorization")
        {
            return (await GetPaymentAsync(pending.Id, cancellationToken))!;
        }

        var (_, payment, _) = await ChangeAsync(
            pending.Id,
            (_, _, payment) =>
            {
                if (payment.Status == PaymentStatus.Authorizing)
                {
                    if (status is "Declined" or "Cancelled" or "Expired")
                    {
                        payment.Refuse();
                    }
                    else
                    {
                        payment.Approve();
                    }
                }

                return Task.FromResult<string?>(null);
            },
            cancellationToken);

        return View(payment);
    }

    /// <summary>Runs the change while the account is locked and saves it also after a refusal, because a wrong PIN must be counted.</summary>
    private async Task<(Account Account, Payment Payment, string? Error)> ChangeAsync(
        Guid paymentId, Func<BankDbContext, Account, Payment, Task<string?>> change, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var accountId = await db.Payments.Where(p => p.Id == paymentId).Select(p => p.AccountId).SingleAsync(cancellationToken);
        var account = (await db.LockAccountAsync(accountId, cancellationToken))!;
        var payment = await db.Payments.Include(p => p.Hold).SingleAsync(p => p.Id == paymentId, cancellationToken);

        var error = await change(db, account, payment);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return (account, payment, error);
    }

    private PaymentView View(Payment payment) => PaymentView.From(payment, clock.GetUtcNow());
}
