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
    public static async Task<HttpClient> CreateFreeStoreOwnerAsync(this FlorunaApiFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        var slug = TestApi.NewSlug();
        var email = $"dona@{slug}.com.br";
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<FlorunaDbContext>();
            var tenant = Tenant.Create("Loja Grátis", slug, DateTimeOffset.UtcNow).Value;
            db.Tenants.Add(tenant);
            using (scope.ServiceProvider.GetRequiredService<TenantContext>().Enter(new ResolvedTenant(tenant.Id, slug, tenant.Status, TenantPlan.Free)))
            {
                var hash = scope.ServiceProvider.GetRequiredService<IPasswordHasher>().Hash(TestApi.StrongPassword);
                db.StaffUsers.Add(StaffUser.Create(tenant.Id, "Dona", Email.Create(email).Value, hash, Roles.Master, DateTimeOffset.UtcNow).Value);
                await db.SaveChangesAsync();
            }
        }

        return factory.ForStore(slug, await factory.LoginStaffAsync(slug, email));
    }
}
