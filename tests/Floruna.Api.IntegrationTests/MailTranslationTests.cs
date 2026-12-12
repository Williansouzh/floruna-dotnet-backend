using System.Net;
using System.Net.Http.Json;
using Floruna.Api.IntegrationTests.Support;
using Floruna.Application.Abstractions;
using Floruna.Domain.Platform;
using Floruna.Infrastructure.Outbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Floruna.Api.IntegrationTests;

/// <summary>Os e-mails do .NET leem as traduções publicadas pelo superadmin (chaves <c>api.*</c>) por cima do arquivo.</summary>
[Collection(ApiCollection.Name)]
public sealed class MailTranslationTests(FlorunaApiFactory factory)
{
    private static async Task DrainAsync(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> api)
    {
        var processor = api.Services.GetRequiredService<OutboxProcessor>();
        for (var i = 0; i < 100 && await processor.ProcessOnceAsync(CancellationToken.None) > 0; i++)
        {
        }
    }

    private static async Task<string> NameOfAsync(StoreKit store)
    {
        var name = string.Empty;
        await store.SeedAsync(async (db, tenant) => name = (await db.Tenants.AsNoTracking().SingleAsync(t => t.Id == tenant)).Name);
        return name;
    }

    private async Task<EmailMessage> OrderEmailAsync(StoreKit store, string buyer)
    {
        var mail = new CapturingEmailTransport();
        using var api = factory.WithEmail(mail); // host novo: cache de traduções vazio
        await DrainAsync(api);
        await store.PlaceBuyerOrderAsync(buyer);
        await DrainAsync(api);
        return await mail.WaitForAsync(buyer);
    }

    [Fact]
    public async Task A_published_override_replaces_the_file_text_and_removing_it_brings_the_file_back()
    {
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Complete);
        var superAdmin = await factory.NewSuperAdminAsync();
        var name = await NameOfAsync(store);
        var key = "api.orderConfirmation.subject";
        try
        {
            (await superAdmin.PutAsJsonAsync("/api/v1/i18n/overrides", new { locale = "pt-BR", key, value = "🌷 Obrigado! Pedido na {store}", baselineHash = "h1" })).StatusCode.ShouldBe(HttpStatusCode.NoContent);

            var custom = await OrderEmailAsync(store, $"c1-{Guid.NewGuid():N}@teste.com.br");
            custom.Subject.ShouldBe($"🌷 Obrigado! Pedido na {name}");
            custom.TextBody.ShouldContain("Cliente Teste"); // o resto continua vindo do arquivo (intro com {name})
        }
        finally
        {
            (await superAdmin.DeleteAsync($"/api/v1/i18n/overrides/pt-BR/{key}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }

        var baseline = await OrderEmailAsync(store, $"c2-{Guid.NewGuid():N}@teste.com.br");
        baseline.Subject.ShouldBe($"✅ Pedido recebido — {name}");
    }

    [Fact]
    public async Task An_override_of_another_language_does_not_touch_a_store_in_portuguese()
    {
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Complete);
        var superAdmin = await factory.NewSuperAdminAsync();
        var key = "api.orderStatus.heading";
        try
        {
            (await superAdmin.PutAsJsonAsync("/api/v1/i18n/overrides", new { locale = "en-US", key, value = "Update: {status}", baselineHash = "h2" })).StatusCode.ShouldBe(HttpStatusCode.NoContent);
            var email = await OrderEmailAsync(store, $"c3-{Guid.NewGuid():N}@teste.com.br");
            email.Subject.ShouldStartWith("✅ Pedido recebido");
            email.TextBody.ShouldNotContain("Update:");
        }
        finally
        {
            (await superAdmin.DeleteAsync($"/api/v1/i18n/overrides/en-US/{key}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }
    }

    [Fact]
    public async Task The_order_confirmation_lists_the_items_and_the_total_in_the_store_currency()
    {
        var store = await factory.CreateStoreOnPlanAsync(TenantPlan.Complete);
        var email = await OrderEmailAsync(store, $"c4-{Guid.NewGuid():N}@teste.com.br");
        email.TextBody.ShouldContain("Pedido recebido!");
        email.TextBody.ShouldContain("R$");
        email.TextBody.ShouldContain("100,00");
    }
}

internal static class MailOrderSupport
{
    public static async Task PlaceBuyerOrderAsync(this StoreKit store, string email)
    {
        var product = await store.ProductAsync(price: 10_000);
        var response = await store.Shopper.PostAsJsonAsync("/api/v1/orders", new
        {
            customerName = "Cliente Teste",
            customerPhone = "(11) 99999-0000",
            customerEmail = email,
            items = new[] { new { productId = product, quantity = 1 } },
            deliveryMethod = "retirada",
        });
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
    }
}
