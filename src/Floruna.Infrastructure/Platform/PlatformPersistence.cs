using Floruna.Domain.Platform;
using Floruna.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Floruna.Infrastructure.Platform;

internal sealed class BillingEventConfiguration : IEntityTypeConfiguration<BillingEvent>
{
    public void Configure(EntityTypeBuilder<BillingEvent> builder)
    {
        builder.ToTable("billing_events");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).ValueGeneratedNever();
        builder.HasIndex(e => new { e.TenantId, e.CreatedAt });
        builder.HasOne<Tenant>().WithMany().HasForeignKey(e => e.TenantId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class StorageUsageConfiguration : IEntityTypeConfiguration<StorageUsage>
{
    public void Configure(EntityTypeBuilder<StorageUsage> builder)
    {
        builder.ToTable("storage_usages", t => t.HasCheckConstraint("ck_storage_usages_non_negative", "used_bytes >= 0"));
        builder.HasKey(s => s.Id);
        builder.Property(s => s.Id).ValueGeneratedNever();
        builder.HasIndex(s => s.TenantId).IsUnique();
        builder.HasOne<Tenant>().WithOne().HasForeignKey<StorageUsage>(s => s.TenantId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class BillingEventRepository(FlorunaDbContext db) : IBillingEventRepository
{
    public void Add(BillingEvent entry) => db.Set<BillingEvent>().Add(entry);

    public async Task<IReadOnlyList<BillingEvent>> ListRecentAsync(int limit, CancellationToken cancellationToken) =>
        await db.Set<BillingEvent>().AsNoTracking().OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id).Take(limit).ToListAsync(cancellationToken);
}

/// <summary>
/// Contador atômico: a condição "cabe na cota" roda DENTRO do UPDATE, então uploads concorrentes não furam o limite.
/// O filtro por loja do EF vale para o <c>ExecuteUpdate</c>.
/// </summary>
internal sealed class StorageUsageStore(FlorunaDbContext db) : IStorageUsageStore
{
    public async Task<(StorageReserveStatus Status, long UsedBytes)> ReserveAsync(long bytes, long quotaBytes, long? seedUsedBytes, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var usage = db.Set<StorageUsage>();
        var existing = await usage.AsNoTracking().FirstOrDefaultAsync(cancellationToken);
        if (existing is not { Initialized: true })
        {
            if (seedUsedBytes is null)
            {
                return (StorageReserveStatus.NeedsInit, existing?.UsedBytes ?? 0);
            }

            await SeedAsync(Math.Max(0, seedUsedBytes.Value), now, cancellationToken);
        }

        var updated = await usage.Where(s => s.Initialized && s.UsedBytes + bytes <= quotaBytes)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.UsedBytes, s => s.UsedBytes + bytes).SetProperty(s => s.UpdatedAt, now), cancellationToken);
        var used = await usage.AsNoTracking().Select(s => s.UsedBytes).FirstOrDefaultAsync(cancellationToken);
        return (updated == 0 ? StorageReserveStatus.Exceeded : StorageReserveStatus.Ok, used);
    }

    public async Task<long> ReleaseAsync(long bytes, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var usage = db.Set<StorageUsage>();
        await usage.Where(s => s.Initialized)
            .ExecuteUpdateAsync(set => set
                .SetProperty(s => s.UsedBytes, s => s.UsedBytes - bytes < 0 ? 0 : s.UsedBytes - bytes)
                .SetProperty(s => s.UpdatedAt, now), cancellationToken);
        return await usage.AsNoTracking().Where(s => s.Initialized).Select(s => s.UsedBytes).FirstOrDefaultAsync(cancellationToken);
    }

    private async Task SeedAsync(long usedBytes, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var usage = db.Set<StorageUsage>();
        // Já existe linha não semeada: semeia. Senão, insere (o índice único resolve a corrida entre semeadores).
        var seeded = await usage.Where(s => !s.Initialized)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.UsedBytes, usedBytes).SetProperty(s => s.Initialized, true).SetProperty(s => s.UpdatedAt, now), cancellationToken);
        if (seeded > 0 || await usage.AnyAsync(cancellationToken))
        {
            return;
        }

        try
        {
            usage.Add(StorageUsage.Seed(db.TenantContext.RequiredTenantId, usedBytes, now));
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Floruna.Application.Abstractions.UniqueConstraintViolationException)
        {
            // Outra reserva concorrente semeou primeiro.
            db.ChangeTracker.Clear();
        }
    }
}
