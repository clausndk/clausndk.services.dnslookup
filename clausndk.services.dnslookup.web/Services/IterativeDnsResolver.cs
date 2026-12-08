using System.Diagnostics;
using DnsClient;
using System.Net;
using ARecord = DnsClient.Protocol.ARecord;
using AaaaRecord = DnsClient.Protocol.AaaaRecord;
using CNameRecord = DnsClient.Protocol.CNameRecord;
using MxRecord = DnsClient.Protocol.MxRecord;
using NsRecord = DnsClient.Protocol.NsRecord;
using PtrRecord = DnsClient.Protocol.PtrRecord;
using SoaRecord = DnsClient.Protocol.SoaRecord;
using TxtRecord = DnsClient.Protocol.TxtRecord;
using DnsResponseCode = DnsClient.DnsResponseCode;

namespace clausndk.services.dnslookup.web.Services;

/// <summary>
/// Performs non-cached, non-recursive DNS lookups by walking the delegation
/// chain from the root servers down to the authoritative servers for the
/// queried name. Referrals are followed, but CNAME records in the answer are
/// returned as-is and never resolved further - the caller must look up the
/// CNAME target manually.
/// </summary>
public class IterativeDnsResolver
{
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(3);
    private const int MaxReferralHops = 16;

    private static readonly string[] RootServerIps =
    [
        "198.41.0.4", "170.247.170.2", "192.33.4.12", "199.7.91.13", "192.203.230.10",
        "192.5.5.241", "192.112.36.4", "198.97.190.53", "192.36.148.17", "192.58.128.30",
        "193.0.14.129", "199.7.83.42", "202.12.27.33",
        "2001:500:2::c"
    ];

    private readonly List<NameServer> _rootServers =
        RootServerIps.Select(ip => NameServer.ToNameServer(IPAddress.Parse(ip))).ToList();

    public async Task<DnsLookupResult> ResolveAsync(string name, string type, CancellationToken cancellationToken)
    {
        if (!Enum.TryParse<QueryType>(type, ignoreCase: true, out var queryType))
        {
            throw new ArgumentException($"Unsupported record type '{type}'.");
        }

        var started = Stopwatch.GetTimestamp();
        var trace = new List<string>();

        // Authoritative servers on the walk are occasionally unresponsive;
        // retry the whole walk a few times before giving up.
        DnsLookupResult? result = null;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                result = await WalkAsync(name.TrimEnd('.'), queryType, _rootServers, trace, 0, cancellationToken);
                break;
            }
            catch (DnsResponseException) when (attempt < 3 && !cancellationToken.IsCancellationRequested)
            {
                trace.Add($"Attempt {attempt} failed, retrying");
            }
        }

        result!.ElapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        result.Trace = trace;
        return result;
    }

    private async Task<DnsLookupResult> WalkAsync(
        string name, QueryType queryType, IReadOnlyList<NameServer> servers,
        List<string> trace, int depth, CancellationToken cancellationToken)
    {
        if (depth > MaxReferralHops)
        {
            return new DnsLookupResult
            {
                Name = name,
                Type = queryType.ToString(),
                Status = "ReferralLimitExceeded",
                Trace = trace
            };
        }

        var client = CreateClient(servers);
        var serverLabel = string.Join(", ", servers.Select(s => s.Address));
        trace.Add($"Querying {serverLabel} for {name} {queryType}");

        IDnsQueryResponse response;
        try
        {
            response = await client.QueryAsync(name, queryType, QueryClass.IN, cancellationToken);
        }
        catch (DnsResponseException ex)
        {
            if (ex.Code == DnsResponseCode.NotExistentDomain)
            {
                // DnsClient throws for NXDOMAIN; map it back to a normal result.
                return new DnsLookupResult
                {
                    Name = name,
                    Type = queryType.ToString(),
                    Status = "NXDomain",
                    Server = serverLabel,
                    Trace = trace
                };
            }

            throw;
        }

        var header = response.Header;
        if (header.ResponseCode != DnsHeaderResponseCode.NoError)
        {
            return new DnsLookupResult
            {
                Name = name,
                Type = queryType.ToString(),
                Status = header.ResponseCode.ToString(),
                Server = serverLabel,
                Trace = trace
            };
        }

        // Answer records for the requested type, plus CNAMEs which we surface
        // but deliberately do not follow.
        var answerRecords = MapRecords(response.Answers).ToList();
        var relevant = answerRecords
            .Where(r => r.Type == queryType.ToString()
                || (r.Type == "CNAME" && queryType != QueryType.CNAME))
            .ToList();

        if (relevant.Count > 0)
        {
            return new DnsLookupResult
            {
                Name = name,
                Type = queryType.ToString(),
                Status = "NoError",
                Authoritative = header.HasAuthorityAnswer,
                Server = serverLabel,
                Answers = answerRecords,
                Trace = trace
            };
        }

        // No answer: an SOA in the authority section means the zone is
        // authoritative but has no record of this type (NODATA/NXDOMAIN).
        var authorityRecords = MapRecords(response.Authorities).ToList();
        if (header.HasAuthorityAnswer || authorityRecords.Any(r => r.Type == "SOA"))
        {
            return new DnsLookupResult
            {
                Name = name,
                Type = queryType.ToString(),
                Status = "NoError",
                Authoritative = header.HasAuthorityAnswer,
                Server = serverLabel,
                Answers = [],
                Authority = authorityRecords,
                Trace = trace
            };
        }

        // Otherwise the response is a referral: find the delegated name servers.
        var delegation = authorityRecords
            .Where(r => r.Type == "NS")
            .Select(r => r.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (delegation.Count == 0)
        {
            return new DnsLookupResult
            {
                Name = name,
                Type = queryType.ToString(),
                Status = "NoError",
                Authoritative = header.HasAuthorityAnswer,
                Server = serverLabel,
                Answers = [],
                Authority = authorityRecords,
                Trace = trace
            };
        }

        trace.Add($"Referral to: {string.Join(", ", delegation)}");

        // Use glue records from the additional section when present.
        var glue = response.Additionals
            .OfType<ARecord>().Select(a => (host: NoDot(a.DomainName), ip: a.Address.ToString()))
            .Concat(response.Additionals
                .OfType<AaaaRecord>().Select(a => (host: NoDot(a.DomainName), ip: a.Address.ToString())))
            .ToLookup(g => g.host, g => g.ip, StringComparer.OrdinalIgnoreCase);

        var nextServers = new List<NameServer>();
        foreach (var ns in delegation)
        {
            foreach (var ip in glue[ns])
            {
                if (IPAddress.TryParse(ip, out var address))
                {
                    nextServers.Add(NameServer.ToNameServer(address));
                }
            }
        }

        // No glue available: resolve the NS hostnames themselves iteratively.
        if (nextServers.Count == 0)
        {
            foreach (var ns in delegation)
            {
                trace.Add($"No glue for {ns}, resolving its address");
                var nsResult = await WalkAsync(ns, QueryType.A, _rootServers, trace, depth + 1, cancellationToken);
                foreach (var record in nsResult.Answers.Where(r => r.Type is "A" or "AAAA"))
                {
                    if (IPAddress.TryParse(record.Value, out var address))
                    {
                        nextServers.Add(NameServer.ToNameServer(address));
                    }
                }

                if (nextServers.Count > 0)
                {
                    break;
                }
            }
        }

        if (nextServers.Count == 0)
        {
            return new DnsLookupResult
            {
                Name = name,
                Type = queryType.ToString(),
                Status = "ReferralUnresolved",
                Server = serverLabel,
                Trace = trace
            };
        }

        return await WalkAsync(name, queryType, nextServers, trace, depth + 1, cancellationToken);
    }

    private static ILookupClient CreateClient(IReadOnlyList<NameServer> servers) =>
        new LookupClient(new LookupClientOptions(servers.ToArray())
        {
            UseCache = false,
            UseRandomNameServer = true,
            AutoResolveNameServers = false,
            Recursion = false,
            Retries = 2,
            Timeout = QueryTimeout
        });

    private static string NoDot(DnsString dnsString) => dnsString.ToString().TrimEnd('.');

    private static IEnumerable<DnsRecord> MapRecords(IEnumerable<DnsClient.Protocol.ResourceRecordInfo> records)
    {
        foreach (var record in records)
        {
            yield return new DnsRecord
            {
                Name = NoDot(record.DomainName),
                Type = record.RecordType.ToString(),
                Ttl = record.TimeToLive,
                Value = record switch
                {
                    ARecord a => a.Address.ToString(),
                    AaaaRecord aaaa => aaaa.Address.ToString(),
                    CNameRecord cname => NoDot(cname.CanonicalName),
                    NsRecord ns => NoDot(ns.NSDName),
                    MxRecord mx => $"{mx.Preference} {NoDot(mx.Exchange)}",
                    TxtRecord txt => string.Join("", txt.Text),
                    SoaRecord soa => $"{NoDot(soa.MName)} {NoDot(soa.RName)} serial={soa.Serial} refresh={soa.Refresh} retry={soa.Retry} expire={soa.Expire} minimum={soa.Minimum}",
                    PtrRecord ptr => NoDot(ptr.PtrDomainName),
                    _ => record.ToString() ?? string.Empty
                }
            };
        }
    }
}
