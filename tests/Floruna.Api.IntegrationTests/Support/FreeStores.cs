using Floruna.Application.Abstractions;
using Floruna.Domain.Identity;
using Floruna.Domain.Platform;
using Floruna.Infrastructure.Persistence;
using Floruna.SharedKernel;
using Microsoft.Extensions.DependencyInjection;

namespace Floruna.Api.IntegrationTests.Support;

public static class FreeStores
{
    /// <summary>Loja no plano grátis SEM o teste do Pro (o signup sempre começa com teste), com o dono já logado.</summary>
    public static async Task<HttpClient> CreateFreeStoreOwnerAsync(this FlorunaApiFactory factory) => (await factory.CreateStoreOnPlanAsync(TenantPlan.Free)).Admin;

    /// <summary>Loja com o plano PAGO dado (ex.: Completo, que libera fiscal e integrações), com o dono já logado.</summary>
    public static async Task<StoreKit> CreateStoreOnPlanAsync(this FlorunaApiFactory factory, TenantPlan plan)
    {
        ArgumentNullException.ThrowIfNull(factory);
        var slug = TestApi.NewSlug();
        Guid tenantId;
        var email = $"dona@{slug}.com.br";
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<FlorunaDbContext>();
            var tenant = Tenant.Create("Loja Grátis", slug, DateTimeOffset.UtcNow).Value;
            tenant.SetPlan(plan, null, DateTimeOffset.UtcNow);
            db.Tenants.Add(tenant);
            tenantId = tenant.Id.Value;
            using (scope.ServiceProvider.GetRequiredService<TenantContext>().Enter(new ResolvedTenant(tenant.Id, slug, tenant.Status, plan)))
            {
                var hash = scope.ServiceProvider.GetRequiredService<IPasswordHasher>().Hash(TestApi.StrongPassword);
                db.StaffUsers.Add(StaffUser.Create(tenant.Id, "Dona", Email.Create(email).Value, hash, Roles.Master, DateTimeOffset.UtcNow).Value);
                await db.SaveChangesAsync();
            }
        }

        return new StoreKit(factory, slug, email, tenantId, await factory.LoginStaffAsync(slug, email));
    }
}
