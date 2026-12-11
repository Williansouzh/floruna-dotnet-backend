using System.Net;
using System.Net.Http.Json;
using Floruna.Api.IntegrationTests.Support;

namespace Floruna.Api.IntegrationTests;

/// <summary>Trilha de auditoria: só o dono lê, filtrada por ação, paginada e restrita à própria loja.</summary>
[Collection(ApiCollection.Name)]
public sealed class AuditTests(FlorunaApiFactory factory)
{
    [Fact]
    public async Task Owner_reads_the_trail_paginated_and_filtered_by_action()
    {
        var (slug, email) = await factory.SignupStoreAsync();
        var owner = factory.ForStore(slug, await factory.LoginStaffAsync(slug, email));
        for (var i = 0; i < 3; i++)
        {
            (await owner.PostAsJsonAsync("/api/v1/users", new { name = "Pessoa da Equipe", email = $"gerente{i}@{slug}.com.br", password = TestApi.StrongPassword, role = "gerente" }))
                .StatusCode.ShouldBe(HttpStatusCode.Created);
        }

        var response = await owner.GetAsync("/api/v1/audit?limit=2&page=1");
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        using var body = await response.ReadJsonAsync();
        body.Data().GetProperty("total").GetInt32().ShouldBe(3);
        body.Data().GetProperty("pages").GetInt32().ShouldBe(2);
        var first = body.Data().GetProperty("items")[0];
        first.GetProperty("action").GetString().ShouldBe("team.changed");
        first.GetProperty("actorEmail").GetString().ShouldBe(email);
        first.GetProperty("actorRole").GetString().ShouldBe("master");
        first.GetProperty("changedFields").GetArrayLength().ShouldBe(0);
        first.TryGetProperty("tenantId", out _).ShouldBeFalse();

        using var filtered = await (await owner.GetAsync("/api/v1/audit?action=domain.changed&limit=abc")).ReadJsonAsync();
        filtered.Data().GetProperty("total").GetInt32().ShouldBe(0);
        filtered.Data().GetProperty("items").GetArrayLength().ShouldBe(0);

        var manager = factory.ForStore(slug, await factory.LoginStaffAsync(slug, $"gerente0@{slug}.com.br"));
        (await manager.GetAsync("/api/v1/audit")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await factory.ForStore(slug).GetAsync("/api/v1/audit")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        var (otherSlug, otherEmail) = await factory.SignupStoreAsync();
        var other = factory.ForStore(otherSlug, await factory.LoginStaffAsync(otherSlug, otherEmail));
        using var otherBody = await (await other.GetAsync("/api/v1/audit")).ReadJsonAsync();
        otherBody.Data().GetProperty("total").GetInt32().ShouldBe(0);
    }
}
