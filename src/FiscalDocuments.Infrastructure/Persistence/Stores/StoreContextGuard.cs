using System.Transactions;

namespace FiscalDocuments.Infrastructure.Persistence.Stores;

internal static class StoreContextGuard
{
    public static void EnsureIndependentWrite(FiscalDocumentsDbContext context)
    {
        if (context.Database.CurrentTransaction is not null || Transaction.Current is not null)
        {
            throw new InvalidOperationException("Store writes require an independent transaction.");
        }

        if (context.ChangeTracker.HasChanges())
        {
            throw new InvalidOperationException("Store writes require a context without pending changes.");
        }
    }
}
