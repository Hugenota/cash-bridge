using CashBridge.Simulators.Provider.Customers;
using CashBridge.Ui;

namespace CashBridge.Simulators.Provider;

/// <summary>What a payment means to the customer. The names are used in the keys of the labels.</summary>
internal enum PaymentStage
{
    AwaitingConsent,
    Expired,
    InProgress,
    PaidOut,
    PartlyPaidOut,
    Released,
    Declined,
    DeclinedByCustomer,
    Cancelled,
}

internal static class PaymentStages
{
    public static PaymentStage GetStage(this PaymentView payment, DateTimeOffset now) => payment.Status switch
    {
        PaymentStatus.AwaitingConsent => payment.ExpiresAt > now ? PaymentStage.AwaitingConsent : PaymentStage.Expired,
        PaymentStatus.Completed => payment.PaidAmount < payment.Amount ? PaymentStage.PartlyPaidOut : PaymentStage.PaidOut,
        PaymentStatus.Returned or PaymentStatus.Refused => PaymentStage.Released,
        PaymentStatus.Declined when payment.DeclineReason == DeclineReason.Customer => PaymentStage.DeclinedByCustomer,
        PaymentStatus.Declined => PaymentStage.Declined,
        PaymentStatus.Cancelled => PaymentStage.Cancelled,
        _ => PaymentStage.InProgress,
    };

    /// <summary>The transaction state with the same look, so that badges of all applications are alike.</summary>
    public static TransactionStatus GetLook(this PaymentStage stage) => stage switch
    {
        PaymentStage.AwaitingConsent => TransactionStatus.AwaitingAuthorization,
        PaymentStage.PaidOut or PaymentStage.PartlyPaidOut => TransactionStatus.Completed,
        PaymentStage.Declined => TransactionStatus.Declined,
        PaymentStage.Released => TransactionStatus.Reversed,
        PaymentStage.DeclinedByCustomer or PaymentStage.Cancelled => TransactionStatus.Cancelled,
        PaymentStage.Expired => TransactionStatus.Expired,
        _ => TransactionStatus.Authorized,
    };
}
