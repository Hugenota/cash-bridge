using CashBridge.SharedKernel.Events;
using CashBridge.Transactions.Contracts;
using Microsoft.Extensions.Logging;

namespace CashBridge.Reconciliation;

/// <summary>
/// Hands an approved decision over to the transaction, as many times as it takes. The transaction carries it out once and
/// answers with an event, which closes the case.
/// </summary>
[EventHandlerName("reconciliation.carry_decision_out")]
internal sealed partial class DecisionCarrier(
    ReconciliationDbContext context, IWithdrawalDisputes withdrawals, TimeProvider clock, ILogger<DecisionCarrier> logger)
    : IIntegrationEventHandler<DecisionApproved>
{
    public async Task HandleAsync(DecisionApproved integrationEvent, CancellationToken cancellationToken)
    {
        var decision = new WithdrawalDecision(
            integrationEvent.ProposalId,
            integrationEvent.TransactionId,
            integrationEvent.TransactionVersion,
            integrationEvent.Kind,
            integrationEvent.Dispensed,
            integrationEvent.Actor);
        if ((await withdrawals.DecideAsync(decision, cancellationToken)) is { IsSuccess: false } refusal)
        {
            LogRefused(integrationEvent.CaseId, integrationEvent.TransactionId.Value, refusal.Error.Code);
            (await context.FindForUpdateAsync(integrationEvent.CaseId, cancellationToken))
                ?.Reopen(integrationEvent.ProposalId, clock.GetUtcNow());
        }
    }

    [LoggerMessage(LogLevel.Warning, "The approved decision in case {CaseId} about transaction {TransactionId} was not carried out: {Reason}.")]
    private partial void LogRefused(Guid caseId, Guid transactionId, string reason);
}
