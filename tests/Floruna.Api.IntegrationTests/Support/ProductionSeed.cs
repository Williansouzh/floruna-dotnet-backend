using System.Net;
using System.Net.Http.Json;
using Floruna.Application.Abstractions;
using Floruna.Domain.Inventory;
using Floruna.Domain.Platform;
using Floruna.Infrastructure.Persistence;
using Floruna.SharedKernel;
using Microsoft.Extensions.DependencyInjection;

namespace Floruna.Api.IntegrationTests.Support;

/// <summary>Atalhos de teste para compor/produzir: materiais e lotes entram direto no banco (a API de inventory-items ainda não existe).</summary>
public static class ProductionSeed
{
    /// <summary>Roda <paramref name="work"/> com o contexto da loja ligado, como um request dela faria.</summary>
    public static async Task SeedAsync(this StoreKit store, Func<FlorunaDbContext, TenantId, Task> work)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(work);
        using var scope = store.Factory.Services.CreateScope();
        var tenantId = new TenantId(store.TenantId);
        using (scope.ServiceProvider.GetRequiredService<TenantContext>().Enter(new ResolvedTenant(tenantId, store.Slug, TenantStatus.Active, TenantPlan.Free)))
        {
            await work(scope.ServiceProvider.GetRequiredService<FlorunaDbContext>(), tenantId);
        }
    }

    /// <summary>Cria um material (e, se pedido, um lote com saldo) e devolve o id.</summary>
    public static async Task<Guid> MaterialAsync(
        this StoreKit store, string unit = "stem", int stock = 0, long unitCostCents = 150, string type = InventoryItemTypes.Material, bool active = true, DateTimeOffset? expiresAt = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        var id = Guid.Empty;
        await store.SeedAsync(async (db, tenant) =>
        {
            var item = InventoryItem.Create(tenant, $"M{Guid.NewGuid():N}"[..12], "Rosa vermelha", type, unit, DateTimeOffset.UtcNow).Value;
            if (!active)
            {
                item.Deactivate(DateTimeOffset.UtcNow);
            }

            db.InventoryItems.Add(item);
            if (stock > 0)
            {
                db.InventoryLots.Add(InventoryLot.Receive(tenant, item.Id, stock, expiresAt, unitCostCents, DateTimeOffset.UtcNow).Value);
            }

            await db.SaveChangesAsync();
            id = item.Id;
        });
        return id;
    }

    /// <summary>Cria um produto com uma variação (ativa) e devolve (productId, variantId).</summary>
    public static async Task<(string ProductId, string VariantId)> ProductWithVariantAsync(this StoreKit store)
    {
        ArgumentNullException.ThrowIfNull(store);
        var response = await store.Admin.PostAsJsonAsync("/api/v1/products", new
        {
            name = $"Buquê {Guid.NewGuid():N}"[..20],
            shortDescription = "Uma descrição curta",
            description = "Uma descrição longa o suficiente.",
            category = "buques",
            price = 12_000,
            images = new[] { "https://cdn.test/1.webp" },
            stock = 0,
            isActive = true,
            isFeatured = false,
            variants = new[] { new { label = "Médio", price = 12_000 } },
        });
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        using var body = await response.ReadJsonAsync();
        var product = body.Data().GetProperty("product");
        return (product.GetProperty("id").GetString()!, product.GetProperty("variants")[0].GetProperty("id").GetString()!);
    }
}

public static class ProductionJobSeed
{
    /// <summary>Planeja um job com uma linha por material informado (quantidade por unidade, perda e obrigatoriedade).</summary>
    public static async Task<Guid> JobAsync(
        this StoreKit store, int quantity = 1, string? dueDate = "2030-05-12", params (Guid Item, decimal PerUnit, decimal Waste, bool Required)[] lines)
    {
        ArgumentNullException.ThrowIfNull(store);
        var id = Guid.Empty;
        await store.SeedAsync(async (db, tenant) =>
        {
            var job = Floruna.Domain.Production.AssemblyJob.Plan(tenant, Guid.NewGuid(), 0, null, "Buquê de rosas", quantity, Guid.NewGuid(), 1,
                lines.Select(l => new Floruna.Domain.Production.AssemblyJobLine(l.Item.ToString(), l.PerUnit, "stem", l.Waste, l.Required, null)), dueDate, DateTimeOffset.UtcNow).Value;
            db.AssemblyJobs.Add(job);
            await db.SaveChangesAsync();
            id = job.Id;
        });
        return id;
    }
}
