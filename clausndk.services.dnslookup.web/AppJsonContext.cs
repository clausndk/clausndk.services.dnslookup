using System.Text.Json.Serialization;
using clausndk.services.dnslookup.web.Services;

namespace clausndk.services.dnslookup.web;

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(DnsLookupResult))]
[JsonSerializable(typeof(ErrorResponse))]
internal partial class AppJsonContext : JsonSerializerContext;

public record ErrorResponse(string Error);
