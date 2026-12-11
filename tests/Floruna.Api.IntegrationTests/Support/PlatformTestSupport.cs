using System.Net.Http.Json;
using Floruna.Application.Abstractions;
using Floruna.Domain.Identity;
using Floruna.Domain.Platform;
using Floruna.Infrastructure.Persistence;
using Floruna.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Floruna.Api.IntegrationTests.Support;

/// <summary>Atalhos de teste para o painel da loja e da plataforma (tema, go-live, superadmin).</summary>
internal static class PlatformTestSupport
{
    /// <summary>Loja nova + master logado. Cada teste cria a sua (isolamento).</summary>
    public static async Task<(string Slug, string Email, HttpClient Owner, Guid TenantId)> NewStoreAsync(this FlorunaApiFactory factory)
    {
        var (slug, email, id) = await factory.SignupStoreWithIdAsync();
        return (slug, email, factory.ForStore(slug, await factory.LoginStaffAsync(slug, email)), id);
    }

    /// <summary>Cria um superadmin dentro de uma loja descartável e devolve um cliente autenticado nela.</summary>
    public static async Task<HttpClient> NewSuperAdminAsync(this FlorunaApiFactory factory)
    {
        var (slug, _) = await factory.SignupStoreAsync();
        var email = $"suporte@{slug}.com.br";
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<FlorunaDbContext>();
            var tenant = await db.Tenants.SingleAsync(t => t.Slug == TenantSlug.FromPersistence(slug));
            scope.ServiceProvider.GetRequiredService<TenantContext>().Set(new ResolvedTenant(tenant.Id, slug, tenant.Status, TenantPlan.Free));
            var hash = scope.ServiceProvider.GetRequiredService<IPasswordHasher>().Hash(TestApi.StrongPassword);
            db.StaffUsers.Add(StaffUser.Create(tenant.Id, "Suporte", Email.Create(email).Value, hash, Roles.SuperAdmin, DateTimeOffset.UtcNow).Value);
            await db.SaveChangesAsync();
        }

        return factory.ForStore(slug, await factory.LoginStaffAsync(slug, email));
    }

    public static async Task<string> CreateProductAsync(this HttpClient admin, string name = "Buquê de Rosas", bool isActive = true)
    {
        var response = await admin.PostAsJsonAsync("/api/v1/products", new
        {
            name,
            shortDescription = "Uma descrição curta",
            description = "Uma descrição longa o suficiente.",
            category = "buques",
            price = 19_900,
            cost = 8_000,
            images = new[] { "https://cdn.test/1.webp" },
            stock = 10,
            isActive,
            isFeatured = false,
        });
        response.EnsureSuccessStatusCode();
        using var body = await response.ReadJsonAsync();
        return body.Data().GetProperty("product").GetProperty("id").GetString()!;
    }

    /// <summary>Cumpre os itens obrigatórios do pré-voo: onboarding, produto ativo e chave Pix.</summary>
    public static async Task PrepareForGoLiveAsync(this HttpClient owner)
    {
        (await owner.PatchAsJsonAsync("/api/v1/tenants/me", new { onboardingCompleted = true })).EnsureSuccessStatusCode();
        await owner.CreateProductAsync();
        (await owner.PutAsJsonAsync("/api/v1/settings", new { pixKey = "dona@loja.com.br", pixReceiverName = "Dona", pixCity = "Sao Paulo" })).EnsureSuccessStatusCode();
    }
}
