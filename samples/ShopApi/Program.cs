// Native AOT check for Sinew.AspNetCore: publishes with PublishAot, starts Kestrel, and calls its own endpoints.
// The exit code is the number of unexpected responses, so a trimming or binding regression fails the run.
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ShopApi;
using Sinew;
using Sinew.AspNetCore;
using Sinew.Messaging;
using Sinew.Transport.InMemory;

var builder = WebApplication.CreateSlimBuilder(args);
builder.WebHost.UseUrls("http://127.0.0.1:5099");
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.TypeInfoResolverChain.Insert(0, ShopJson.Default));
builder.Services.AddAuthentication("Header").AddScheme<AuthenticationSchemeOptions, HeaderAuth>("Header", null);
builder.Services.AddAuthorizationBuilder().AddPolicy("Orders.Place", p => p.RequireAuthenticatedUser().RequireClaim("scope", "orders.write"));
builder.Services.AddAuthorizationBuilder().AddPolicy("Quarantine.Admin", p => p.RequireAuthenticatedUser().RequireClaim("role", "quarantine-admin"));
builder.Services.AddProblemDetails();
builder.Services.AddOpenApi();
builder.Services.AddSinewMessaging(m =>
{
    m.ServiceName = "shop";
    m.UseInMemoryStore();
    m.UseInMemoryTransport();
    m.AddContract(ShopJson.Default.StockChecked, destination: "stock");
    m.Subscribe("stock", "shop-stock");
    m.UseHost();
});
builder.Services.AddSinew().AddShopApiModule().AddSinewAspNetCore();

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.UseSinewCaller();
app.MapCommand<PlaceOrder, OrderReceipt>("/orders");
app.MapQuery<GetProduct, ProductDto>("/products/{sku}");
app.MapGet("/handwritten/{sku}", async (string sku, IDispatcher dispatcher, CancellationToken ct) =>
    (await dispatcher.TrySendAsync(new GetProduct(sku), ct)).IsSuccess ? Results.Ok() : Results.Forbid());
app.MapSinewQuarantine("Quarantine.Admin");
app.MapOpenApi();

await app.StartAsync();
using var client = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:5099") };

async Task<HttpResponseMessage> Send(HttpMethod method, string path, string? claims, object? body = null)
{
    var request = new HttpRequestMessage(method, path);
    if (claims is not null) { request.Headers.Add("X-Claims", claims); }
    if (body is not null) { request.Content = JsonContent.Create((PlaceOrder)body, ShopJson.Default.PlaceOrder); }
    return await client.SendAsync(request);
}

await using (var seed = await app.Services.GetRequiredService<IMessageStore>().BeginTransactionAsync(CancellationToken.None))
{
    await ((IQuarantineTransaction)seed).AddQuarantineAsync(
        new QuarantineEntry { QuarantineId = "q-1", Consumer = "ghost", MessageId = "m-1", Reason = "bad-sku", DeliveryCount = 3, Envelope = new byte[] { 1 }, Payload = new byte[] { 2 } },
        CancellationToken.None);
    await seed.CommitAsync(CancellationToken.None);
}

var failures = 0;
void Expect(string name, HttpStatusCode actual, HttpStatusCode expected)
{
    var ok = actual == expected;
    if (!ok) { failures++; }
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {name}: {(int)actual} (expected {(int)expected})");
}

var cart = Guid.NewGuid();
Expect("place order as shopper", (await Send(HttpMethod.Post, "/orders", "sub=alice;scope=orders.write", new PlaceOrder(cart, "Hanoi"))).StatusCode, HttpStatusCode.OK);
Expect("place order anonymous", (await Send(HttpMethod.Post, "/orders", null, new PlaceOrder(cart, "Hanoi"))).StatusCode, HttpStatusCode.Unauthorized);
Expect("place order without scope", (await Send(HttpMethod.Post, "/orders", "sub=alice", new PlaceOrder(cart, "Hanoi"))).StatusCode, HttpStatusCode.Forbidden);
Expect("place order invalid", (await Send(HttpMethod.Post, "/orders", "sub=alice;scope=orders.write", new PlaceOrder(cart, ""))).StatusCode, HttpStatusCode.BadRequest);
Expect("get product", (await Send(HttpMethod.Get, "/products/SKU-1", "sub=alice")).StatusCode, HttpStatusCode.OK);
Expect("get missing product", (await Send(HttpMethod.Get, "/products/SKU-9", "sub=alice")).StatusCode, HttpStatusCode.NotFound);
Expect("hand-written endpoint dispatches as the shopper", (await Send(HttpMethod.Get, "/handwritten/SKU-1", "sub=alice")).StatusCode, HttpStatusCode.OK);
Expect("hand-written endpoint anonymous", (await Send(HttpMethod.Get, "/handwritten/SKU-1", null)).StatusCode, HttpStatusCode.Forbidden);

using (var openApi = JsonDocument.Parse(await client.GetStringAsync("/openapi/v1.json")))
{
    var paths = openApi.RootElement.GetProperty("paths");
    var documented = paths.TryGetProperty("/orders", out var orders)
        && orders.GetProperty("post").GetProperty("requestBody").GetProperty("content").GetProperty("application/json").GetProperty("schema").GetProperty("$ref").GetString() == "#/components/schemas/PlaceOrder"
        && paths.GetProperty("/products/{sku}").GetProperty("get").GetProperty("parameters")[0].GetProperty("name").GetString() == "sku";
    Expect("mapped routes are in the OpenAPI document", documented ? HttpStatusCode.OK : HttpStatusCode.NotFound, HttpStatusCode.OK);
}

const string Operator = "sub=ops-1;role=quarantine-admin";
Expect("list quarantine as operator", (await Send(HttpMethod.Get, "/sinew/quarantine", Operator)).StatusCode, HttpStatusCode.OK);
Expect("list quarantine anonymous", (await Send(HttpMethod.Get, "/sinew/quarantine", null)).StatusCode, HttpStatusCode.Unauthorized);
Expect("list quarantine without the role", (await Send(HttpMethod.Get, "/sinew/quarantine", "sub=alice")).StatusCode, HttpStatusCode.Forbidden);
Expect("list quarantine with a bad filter", (await Send(HttpMethod.Get, "/sinew/quarantine?status=archived", Operator)).StatusCode, HttpStatusCode.BadRequest);
Expect("read quarantined message", (await Send(HttpMethod.Get, "/sinew/quarantine/q-1", Operator)).StatusCode, HttpStatusCode.OK);
Expect("read missing quarantined message", (await Send(HttpMethod.Get, "/sinew/quarantine/q-9", Operator)).StatusCode, HttpStatusCode.NotFound);
Expect("replay for a consumer the service does not run", (await Send(HttpMethod.Post, "/sinew/quarantine/q-1/replay", Operator)).StatusCode, HttpStatusCode.Conflict);
Expect("discard quarantined message", (await Send(HttpMethod.Post, "/sinew/quarantine/q-1/discard", Operator)).StatusCode, HttpStatusCode.NoContent);
Expect("discard it again", (await Send(HttpMethod.Post, "/sinew/quarantine/q-1/discard", Operator)).StatusCode, HttpStatusCode.NotFound);

await using (var stage = await app.Services.GetRequiredService<IMessageStore>().BeginTransactionAsync(CancellationToken.None))
{
    await app.Services.GetRequiredService<MessageStager>().StageAsync(stage, new StockChecked(Guid.CreateVersion7(), "SKU-1"));
    await stage.CommitAsync(CancellationToken.None);
}

Expect("hosted relay and consumer handle a staged message", await StockCheckedSignal.Handled.WaitAsync(TimeSpan.FromSeconds(15)) ? HttpStatusCode.OK : HttpStatusCode.RequestTimeout, HttpStatusCode.OK);

await app.StopAsync();
return failures;
