namespace clausndk.services.dnslookup.web.Services;

public class DnsLookupResult
{
    public required string Name { get; init; }
    public required string Type { get; init; }
    public required string Status { get; init; }
    public bool Authoritative { get; init; }
    public string? Server { get; init; }
    public double? ElapsedMs { get; set; }
    public List<DnsRecord> Answers { get; init; } = [];
    public List<DnsRecord> Authority { get; init; } = [];
    public List<string> Trace { get; set; } = [];

    /// <summary>True when the answer contains a CNAME that was not followed.</summary>
    public bool HasCname => Answers.Any(a => a.Type == "CNAME");
}

public class DnsRecord
{
    public required string Name { get; init; }
    public required string Type { get; init; }
    public int Ttl { get; init; }
    public required string Value { get; init; }
}
