using System.Net;
using System.Net.Http.Json;

namespace Floruna.Api.IntegrationTests.Support;

public static class StaffClients
{
    /// <summary>Cria um funcionário com o papel dado (ex.: <c>gerente</c>, <c>caixa</c>) e devolve o cliente já autenticado.</summary>
    public static async Task<HttpClient> StaffAsync(this StoreKit store, string role)
    {
        ArgumentNullException.ThrowIfNull(store);
        var email = $"{role}{Guid.NewGuid():N}@loja.com.br";
        var created = await store.Admin.PostAsJsonAsync("/api/v1/users", new { name = "Equipe", email, password = TestApi.StrongPassword, role });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        return store.Factory.ForStore(store.Slug, await store.Factory.LoginStaffAsync(store.Slug, email));
    }
}
