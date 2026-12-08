using clausndk.services.dnslookup.web;
using clausndk.services.dnslookup.web.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton<IterativeDnsResolver>();
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.TypeInfoResolver = AppJsonContext.Default);

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

var supportedTypes = new[] { "A", "AAAA", "CNAME", "MX", "NS", "TXT", "SOA", "PTR" };

app.MapGet("api/dns/lookup", async (IterativeDnsResolver resolver, string? name, string? type, HttpContext ctx) =>
{
    if (string.IsNullOrWhiteSpace(name) || Uri.CheckHostName(name.TrimEnd('.')) == UriHostNameType.Unknown)
    {
        return Results.BadRequest(new ErrorResponse("A valid host name is required."));
    }

    var queryType = (type ?? "A").ToUpperInvariant();
    if (!supportedTypes.Contains(queryType))
    {
        return Results.BadRequest(new ErrorResponse($"Unsupported record type '{queryType}'. Supported: {string.Join(", ", supportedTypes)}."));
    }

    try
    {
        var result = await resolver.ResolveAsync(name, queryType, ctx.RequestAborted);
        return Results.Ok(result);
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new ErrorResponse(ex.Message));
    }
    catch (DnsClient.DnsResponseException)
    {
        return Results.Json(new ErrorResponse("No DNS server responded for this query."), statusCode: 502);
    }
});

app.Run();
