using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

internal static class Bench
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task RunAsync(string origin, Dictionary<string, Projection> expected, QueryCount counter)
    {
        using var process = Process.GetCurrentProcess();
        var bytes = new Counts();
        using var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectCallback = async (context, ct) =>
            {
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                await socket.ConnectAsync(context.DnsEndPoint, ct);
                return new Meter(socket, bytes);
            }
        };
        using var client = new HttpClient(handler) { BaseAddress = new Uri(origin) };
        foreach (var forbidden in new[] { "{ tasks { rows { secret } } }", "{ a: tasks { rows { key } } }", "{ history { rows { rows { key } } } }" })
        {
            using var rejected = await client.PostAsJsonAsync("/graphql", new GraphRequest(forbidden));
            if ((int)rejected.StatusCode != 400) throw new InvalidOperationException("Graph shape guard failed");
        }
        string[] protocols = ["rest", "mcp", "graphql"];
        Console.WriteLine("case,protocol,round,ms,httpOut,httpIn,body,json,queries,cpuMs,workingSet,allocated,tokenEstimate,errors");
        foreach (var key in Reads.Cases)
        {
            for (int round = -24; round <= 40; round++)
            {
                for (int j = 0; j < 3; j++)
                {
                    var protocol = protocols[(j + round + 24) % 3];
                    using var request = Request(key, protocol);
                    request.Headers.ConnectionClose = round <= 0;
                    var queries = counter.Count;
                    var tx = bytes.Sent;
                    var rx = bytes.Received;
                    var cpu = process.TotalProcessorTime;
                    var allocations = GC.GetTotalAllocatedBytes();
                    var start = Stopwatch.GetTimestamp();
                    using var response = await client.SendAsync(request);
                    var body = await response.Content.ReadAsByteArrayAsync();
                    var elapsed = Stopwatch.GetElapsedTime(start);
                    var used = process.TotalProcessorTime - cpu;
                    var allocated = GC.GetTotalAllocatedBytes() - allocations;
                    process.Refresh();
                    var decoded = Encoding.UTF8.GetString(body);
                    var payload = decoded.StartsWith('{') ? decoded : decoded.Split('\n')
                        .First(l => l.StartsWith("data: ", StringComparison.Ordinal))[6..];
                    var root = JsonNode.Parse(payload)!;
                    var projection = protocol switch
                    {
                        "mcp" => root["result"]?["structuredContent"],
                        "graphql" => root["data"]?[key],
                        _ => root
                    };
                    if (projection is null || !response.IsSuccessStatusCode)
                        throw new InvalidOperationException($"Invalid response: {protocol}, {response.StatusCode}, {decoded[..Math.Min(decoded.Length, 180)]}");
                    var value = projection.Deserialize<Projection>(Json)!;
                    var error = !value.Rows.SequenceEqual(expected[key].Rows) || bytes.Sent == tx || bytes.Received == rx;
                    var json = JsonSerializer.SerializeToUtf8Bytes(value, Json).Length;
                    var text = protocol == "mcp" ? root["result"]!["content"]![0]!["text"]!.GetValue<string>() : decoded;
                    var tokens = (text.Sum(c => c <= 127 ? 1 : 4) + 3) / 4;
                    if (round >= -19)
                        Console.WriteLine(FormattableString.Invariant($"{key},{protocol},{round},{elapsed.TotalMilliseconds:F4},{bytes.Sent - tx},{bytes.Received - rx},{body.Length},{json},{counter.Count - queries},{used.TotalMilliseconds:F4},{process.WorkingSet64},{allocated},{tokens},{(error ? 1 : 0)}"));
                    if (error) throw new InvalidOperationException("Unequal data or missing wire counters");
                }
            }
        }
    }

    private static HttpRequestMessage Request(string key, string protocol)
    {
        if (protocol == "rest") return new(HttpMethod.Get, "/read/" + key);
        if (protocol == "graphql") return new(HttpMethod.Post, "/graphql")
        {
            Content = JsonContent.Create(new GraphRequest(GraphRequest.Document(key)))
        };
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "tools/call",
                @params = new
                {
                    name = "read_projection",
                    arguments = new { scenario = key },
                    _meta = new Dictionary<string, object>
                    {
                        ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28",
                        ["io.modelcontextprotocol/clientInfo"] = new { name = "fixture", version = "1" },
                        ["io.modelcontextprotocol/clientCapabilities"] = new { }
                    }
                }
            })
        };
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        request.Headers.Add("Mcp-Method", "tools/call");
        request.Headers.Add("Mcp-Name", "read_projection");
        request.Headers.Add("MCP-Protocol-Version", "2026-07-28");
        return request;
    }

    private sealed class Counts
    {
        public long Sent;
        public long Received;
    }

    private sealed class Meter(Socket socket, Counts counts) : NetworkStream(socket, ownsSocket: true)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            var n = await base.ReadAsync(buffer, token);
            Interlocked.Add(ref counts.Received, n);
            return n;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            await base.WriteAsync(buffer, token);
            Interlocked.Add(ref counts.Sent, buffer.Length);
        }
    }
}
