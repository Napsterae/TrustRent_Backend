using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Storage;
using TrustRent.Shared.Security;

namespace TrustRent.Api.Services;

internal static class StorageCommand
{
    internal static async Task<int> ExecuteAsync(string command, IConfiguration config, CancellationToken ct)
    {
        if (config["Storage:Provider"] != "S3") throw new InvalidOperationException("Set Storage__Provider=S3.");
        var keys = new DocumentKeys(config);
        keys.Check();
        using var store = new S3PrivateObjects(config);
        await store.CheckAsync(ct);
        if (command == "--storage-check")
        {
            Console.WriteLine("Four private bucket connections and current document key configuration checked.");
            return 0;
        }
        var options = new DbContextOptionsBuilder<LeasingDbContext>()
            .UseNpgsql(config.GetConnectionString("PostgresConnection")).Options;
        await using var db = new LeasingDbContext(options);
        var archive = new DocumentArchive(options, store, keys);
        var maintenance = new StorageMaintenance(db, archive);
        if (command.StartsWith("--storage-restore=") && Guid.TryParse(command.Split('=', 2)[1], out var id))
        {
            await archive.VerifyAsync(id, restore: true, ct);
            Console.WriteLine($"Recovery copy verified and primary restored for {id:N}.");
            return 0;
        }
        if (command == "--storage-verify")
        {
            var issues = await maintenance.VerifyAllAsync(ct);
            var count = await db.Documents.CountAsync(d => d.State == DocumentState.Ready &&
                (d.Purpose == Purpose.Original || d.Purpose == Purpose.Signed || d.Purpose == Purpose.SigningAudit), ct);
            Console.WriteLine($"Ready archive records: {count}. Verification failures: {issues}.");
            return issues == 0 ? 0 : 1;
        }
        if (command is not ("--storage-inventory" or "--storage-migrate"))
            throw new ArgumentException("Unknown storage command.");
        EncryptionHelperV2.Initialize(config);
        var root = config["Storage:ContractPath"] ?? "./storage/leases";
        var apply = command == "--storage-migrate";
        var ids = await db.Leases.AsNoTracking().Where(l => l.ContractFilePath != null ||
            l.OriginalContractPath != null || l.ContractGeneratedAt != null || l.Signatures.Any(s => s.SignedFilePath != null))
            .OrderBy(l => l.Id).Select(l => l.Id).ToListAsync(ct);
        var failures = 0;
        foreach (var lease in ids)
        {
            try
            {
                var state = await maintenance.ReconcileAsync(lease, root, apply, ct);
                Console.WriteLine($"{lease:N} {state}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failures++;
                Console.WriteLine($"{lease:N} manual review required ({ex.GetType().Name})");
            }
            finally { db.ChangeTracker.Clear(); }
        }
        Console.WriteLine($"Lease references inspected: {ids.Count}. Unresolved: {failures}.");
        return failures == 0 ? 0 : 1;
    }
}
