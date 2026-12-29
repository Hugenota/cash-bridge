using CashBridge.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CashBridge.Transactions;

internal sealed class TransactionsDbContext(DbContextOptions<TransactionsDbContext> options) : ModuleDbContext(options, Schema)
{
    public const string Schema = "transactions";
}
