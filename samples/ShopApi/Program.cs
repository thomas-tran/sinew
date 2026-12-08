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

var builder = WebApplication.CreateSlimBuilder(args);
builder.WebHost.UseUrls("http://127.0.0.1:5099");
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.TypeInfoResolverChain.Insert(0, ShopJson.Default));
builder.Services.AddAuthentication("Header").AddScheme<AuthenticationSchemeOptions, HeaderAuth>("Header", null);
builder.Services.AddAuthorizationBuilder().AddPolicy("Orders.Place", p => p.RequireAuthenticatedUser().RequireClaim("scope", "orders.write"));
builder.Services.AddProblemDetails();
builder.Services.AddSinew().AddShopApiModule().AddSinewAspNetCore();

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapCommand<PlaceOrder, OrderReceipt>("/orders");
app.MapQuery<GetProduct, ProductDto>("/products/{sku}");

await app.StartAsync();
using var client = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:5099") };

async Task<HttpResponseMessage> Send(HttpMethod method, string path, string? claims, object? body = null)
{
    var request = new HttpRequestMessage(method, path);
    if (claims is not null) { request.Headers.Add("X-Claims", claims); }
    if (body is not null) { request.Content = JsonContent.Create((PlaceOrder)body, ShopJson.Default.PlaceOrder); }
    return await client.SendAsync(request);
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

await app.StopAsync();
return failures;
