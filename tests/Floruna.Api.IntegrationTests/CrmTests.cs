using System.Net;
using System.Net.Http.Json;
using Floruna.Api.IntegrationTests.Support;

namespace Floruna.Api.IntegrationTests;

/// <summary>CRM do lojista: carteira de clientes a partir dos pedidos pagos e lembretes de datas.</summary>
[Collection(ApiCollection.Name)]
public sealed class CrmTests(FlorunaApiFactory factory)
{
    [Fact]
    public async Task Yearly_reminder_moves_to_next_year_and_one_off_leaves_the_list()
    {
        var admin = await AdminAsync();
        var created = await admin.PostAsJsonAsync("/api/v1/crm/reminders", new
        {
            customerEmail = " Ana@Exemplo.com.br ",
            customerName = "Ana",
            occasion = "aniversario",
            nextDate = "2026-03-10",
        });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        using var yearly = await created.ReadJsonAsync();
        yearly.Data().GetProperty("customerEmail").GetString().ShouldBe("ana@exemplo.com.br");
        yearly.Data().GetProperty("yearly").GetBoolean().ShouldBeTrue();

        using var oneOff = await (await admin.PostAsJsonAsync("/api/v1/crm/reminders", new
        {
            customerEmail = "bia@exemplo.com.br",
            customerName = "Bia",
            occasion = "casamento",
            nextDate = "2027-01-05",
            yearly = false,
        })).ReadJsonAsync();

        var done = await admin.PostAsync($"/api/v1/crm/reminders/{yearly.Data().GetProperty("id").GetString()}/complete", null);
        done.StatusCode.ShouldBe(HttpStatusCode.Created);
        using (var moved = await done.ReadJsonAsync())
        {
            // Nunca volta para o passado: a próxima ocorrência é no ano seguinte ao atual.
            DateTimeOffset.Parse(moved.Data().GetProperty("nextDate").GetString()!, System.Globalization.CultureInfo.InvariantCulture).Year
                .ShouldBe(DateTimeOffset.UtcNow.Year + 1);
        }

        (await admin.PostAsync($"/api/v1/crm/reminders/{oneOff.Data().GetProperty("id").GetString()}/complete", null)).StatusCode.ShouldBe(HttpStatusCode.Created);
        using var dashboard = await (await admin.GetAsync("/api/v1/crm")).ReadJsonAsync();
        var reminders = dashboard.Data().GetProperty("reminders").EnumerateArray().ToList();
        reminders.Count.ShouldBe(1);
        reminders[0].GetProperty("customerName").GetString().ShouldBe("Ana");

        (await admin.PostAsJsonAsync("/api/v1/crm/reminders", new { customerEmail = "x", customerName = "X", occasion = "natal", nextDate = "amanhã" }))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Contacts_come_from_paid_orders_and_stores_are_isolated()
    {
        var admin = await AdminAsync();
        var productId = await ProductAsync(admin);
        for (var i = 0; i < 2; i++)
        {
            var sale = await admin.PostAsJsonAsync("/api/v1/orders/pos", new
            {
                items = new[] { new { productId, quantity = 1 } },
                payments = new[] { new { method = "pix", amount = 10_000 } },
                customerName = "Carla",
                customerPhone = "11999990000",
            });
            sale.StatusCode.ShouldBe(HttpStatusCode.Created, await sale.Content.ReadAsStringAsync());
        }

        using var body = await (await admin.GetAsync("/api/v1/crm")).ReadJsonAsync();
        // Venda de balcão não tem e-mail: não entra na carteira (como no Nest).
        body.Data().GetProperty("contacts").GetArrayLength().ShouldBe(0);

        var reminder = await admin.PostAsJsonAsync("/api/v1/crm/reminders", new { customerEmail = "ana@exemplo.com.br", customerName = "Ana", occasion = "maes", nextDate = "2027-05-09" });
        using var created = await reminder.ReadJsonAsync();
        var (otherSlug, otherEmail) = await factory.SignupStoreAsync();
        var other = factory.ForStore(otherSlug, await factory.LoginStaffAsync(otherSlug, otherEmail));
        using (var otherBody = await (await other.GetAsync("/api/v1/crm")).ReadJsonAsync())
        {
            otherBody.Data().GetProperty("reminders").GetArrayLength().ShouldBe(0);
        }

        (await other.PostAsync($"/api/v1/crm/reminders/{created.Data().GetProperty("id").GetString()}/complete", null)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await factory.ForStore(otherSlug).GetAsync("/api/v1/crm")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    private async Task<HttpClient> AdminAsync()
    {
        var (slug, email) = await factory.SignupStoreAsync();
        return factory.ForStore(slug, await factory.LoginStaffAsync(slug, email));
    }

    private static async Task<string> ProductAsync(HttpClient admin)
    {
        var response = await admin.PostAsJsonAsync("/api/v1/products", new
        {
            name = $"Produto {Guid.NewGuid():N}"[..20],
            shortDescription = "Uma descrição curta",
            description = "Uma descrição longa o suficiente.",
            category = "buques",
            price = 10_000,
            images = new[] { "https://cdn.test/1.webp" },
            stock = 10,
            isActive = true,
            isFeatured = false,
        });
        using var body = await response.ReadJsonAsync();
        return body.Data().GetProperty("product").GetProperty("id").GetString()!;
    }
}
