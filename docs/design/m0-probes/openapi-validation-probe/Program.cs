using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Validation;

var builder = WebApplication.CreateSlimBuilder(args);
builder.WebHost.UseUrls("http://127.0.0.1:0");
builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.TypeInfoResolverChain.Insert(0, ProbeJsonContext.Default));
builder.Services.AddProblemDetails();
builder.Services.AddValidation();
builder.Services.AddOpenApi();

var app = builder.Build();
app.MapOpenApi();
app.MapPost("/orders", (OrderRequest req) => Results.Ok(new OrderReply(req.Name, req.Qty)));
app.MapPost("/manual-orders", async (HttpContext ctx) =>
{
    var req = await JsonSerializer.DeserializeAsync(
        ctx.Request.Body, ProbeJsonContext.Default.OrderRequest, ctx.RequestAborted);
    if (req is null)
        return Results.BadRequest();
    var validationOptions = ctx.RequestServices.GetRequiredService<IOptions<ValidationOptions>>().Value;
    if (!validationOptions.TryGetValidatableTypeInfo(typeof(OrderRequest), out var typeInfo) || typeInfo is null)
        return Results.Problem("validation metadata missing", statusCode: 500);
    var validateContext = new ValidateContext
    {
        ServiceProvider = ctx.RequestServices,
        ValidationOptions = validationOptions,
    };
    typeInfo.Validate(req, validateContext);
    var validationErrors = validateContext.ValidationErrors;
    if (validationErrors is not null && validationErrors.Count > 0)
        return Results.ValidationProblem(validationErrors
            .ToDictionary(e => e.Key, e => e.Value.Select(v => v.ErrorMessage).ToArray()));
    return Results.Ok(new OrderReply(req.Name, req.Qty));
});

await app.StartAsync();
var address = app.Services.GetRequiredService<IServer>()
    .Features.Get<IServerAddressesFeature>()!.Addresses.First();
using var client = new HttpClient { BaseAddress = new Uri(address) };

var openApi = await client.GetAsync("/openapi/v1.json");
var openApiText = await openApi.Content.ReadAsStringAsync();
if (!openApi.IsSuccessStatusCode || !openApiText.Contains("/orders", StringComparison.Ordinal)
    || !openApiText.Contains("OrderRequest", StringComparison.Ordinal))
    throw new InvalidOperationException($"OpenAPI check failed: {(int)openApi.StatusCode} {openApiText}");
Console.WriteLine("OK OpenAPI document generated (AOT)");

var invalid = await client.PostAsync("/orders",
    new StringContent("{\"name\":\"\",\"qty\":0}", System.Text.Encoding.UTF8, "application/json"));
var invalidBody = await invalid.Content.ReadAsStringAsync();
if (invalid.StatusCode != System.Net.HttpStatusCode.BadRequest)
    throw new InvalidOperationException($"Validation should return 400, got {(int)invalid.StatusCode}: {invalidBody}");
Console.WriteLine("OK Minimal API validation returned 400");

var valid = await client.PostAsync("/orders",
    new StringContent("{\"name\":\"probe\",\"qty\":3}", System.Text.Encoding.UTF8, "application/json"));
var validBody = await valid.Content.ReadAsStringAsync();
if (!valid.IsSuccessStatusCode || !validBody.Contains("probe", StringComparison.Ordinal))
    throw new InvalidOperationException($"Valid request failed: {(int)valid.StatusCode} {validBody}");
Console.WriteLine("OK Minimal API valid request succeeded");

var manualInvalid = await client.PostAsync("/manual-orders",
    new StringContent("{\"name\":\"\",\"qty\":0}", System.Text.Encoding.UTF8, "application/json"));
if (manualInvalid.StatusCode != System.Net.HttpStatusCode.BadRequest)
    throw new InvalidOperationException($"Manual validation should return 400, got {(int)manualInvalid.StatusCode}: {await manualInvalid.Content.ReadAsStringAsync()}");
var manualValid = await client.PostAsync("/manual-orders",
    new StringContent("{\"name\":\"manual\",\"qty\":3}", System.Text.Encoding.UTF8, "application/json"));
var manualValidBody = await manualValid.Content.ReadAsStringAsync();
if (!manualValid.IsSuccessStatusCode || !manualValidBody.Contains("manual", StringComparison.Ordinal))
    throw new InvalidOperationException($"Manual valid request failed: {(int)manualValid.StatusCode} {manualValidBody}");
Console.WriteLine("OK Manual binding validation (ValidatableType + ValidateContext) works");

await app.StopAsync();
Console.WriteLine("=== OpenAPI + Validation AOT probe PASSED ===");

[ValidatableType]
public sealed record OrderRequest([Required] string Name, [Range(1, 10)] int Qty);
public sealed record OrderReply(string Name, int Qty);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(OrderRequest))]
[JsonSerializable(typeof(OrderReply))]
internal sealed partial class ProbeJsonContext : JsonSerializerContext;
