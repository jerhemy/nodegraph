using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NodeGraph.Abstractions;
using Microsoft.Extensions.Logging;

namespace NodeGraph.Nodes.Core;

public enum HttpVerb
{
    Get,
    Post,
    Put,
    Patch,
    Delete,
}

public sealed record HttpResponseData(int Status, IReadOnlyDictionary<string, string> Headers, JsonNode? Body);

public sealed record HttpErrorData(int Status, string Message, JsonNode? Body);

[CredentialType("http.bearer", "Bearer token", Description = "Sent as 'Authorization: Bearer <token>'.")]
public sealed class BearerToken
{
    [CredentialField("Token", Secret = true, Required = true)]
    public required string Token { get; init; }
}

[CredentialType("http.basic", "Username and password", Description = "HTTP Basic authentication.")]
public sealed class BasicLogin
{
    [CredentialField("Username", Required = true)]
    public required string Username { get; init; }

    [CredentialField("Password", Secret = true)]
    public string? Password { get; init; }
}

[Node("http.request", "HTTP Request", Category = "Network", Icon = "globe",
      Description = "Sends an HTTP request and returns the response.")]
public sealed partial class HttpRequestNode(HttpClient http) : NodeBase
{
    [Parameter("Method")]
    public HttpVerb Method { get; set; } = HttpVerb.Get;

    [Parameter("Fail on error", Description = "When off, non-2xx responses go to the Error output.")]
    public bool FailOnError { get; set; } = true;

    [Parameter("Ignore TLS errors",
               Description = "Accept any server certificate (self-signed, wrong host name). Insecure: use only for trusted local devices.")]
    public bool IgnoreTlsErrors { get; set; }

    // Shared across all nodes that opt out of certificate validation; recycles connections so DNS changes are picked up.
    private static readonly Lazy<HttpClient> InsecureClient = new(() => new HttpClient(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
    }));

    [Input("URL", Required = true)]
    public partial string Url { get; set; }

    [Input("Headers")]
    public partial IReadOnlyDictionary<string, string>? Headers { get; set; }

    [Input("Body"), ShowWhen(nameof(Method), HttpVerb.Post, HttpVerb.Put, HttpVerb.Patch)]
    public partial JsonNode? Body { get; set; }

    [Credential("http.bearer")]
    public BearerToken? Auth { get; set; }

    [Credential("http.basic")]
    public BasicLogin? Basic { get; set; }

    [Output("Response")]
    public partial HttpResponseData Response { get; set; }

    [Output("Error")]
    public partial HttpErrorData Error { get; set; }

    public override async ValueTask ExecuteAsync(INodeContext context, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(new HttpMethod(Method.ToString().ToUpperInvariant()), Url);
        foreach (var (name, value) in Headers ?? new Dictionary<string, string>())
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        if (Auth is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Auth.Token);
        }
        else if (Basic is not null)
        {
            var pair = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Basic.Username}:{Basic.Password}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", pair);
        }

        if (Body is not null && Method is not HttpVerb.Get and not HttpVerb.Delete)
        {
            request.Content = new StringContent(Body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        context.Logger.LogInformation("{Method} {Url}{Auth}", request.Method, Url,
            Auth is not null ? " (bearer token)" : Basic is not null ? $" (basic auth as {Basic.Username})" : "");
        if (IgnoreTlsErrors)
        {
            context.Logger.LogWarning("TLS certificate validation is disabled for this request");
        }

        var client = IgnoreTlsErrors ? InsecureClient.Value : http;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var response = await client.SendAsync(request, cancellationToken);
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        var body = ParseBody(text, response.Content.Headers.ContentType?.MediaType);
        var status = (int)response.StatusCode;
        context.Logger.Log(response.IsSuccessStatusCode ? LogLevel.Information : LogLevel.Warning,
            "{Status} {Reason} in {Elapsed:0} ms, {Length} chars of {MediaType}",
            status, response.ReasonPhrase, clock.Elapsed.TotalMilliseconds, text.Length,
            response.Content.Headers.ContentType?.MediaType ?? "unknown content");

        if (response.IsSuccessStatusCode)
        {
            var headers = response.Headers.Concat(response.Content.Headers)
                .ToDictionary(h => h.Key, h => string.Join(", ", h.Value), StringComparer.OrdinalIgnoreCase);
            Response = new HttpResponseData(status, headers, body);
        }
        else if (FailOnError)
        {
            throw new NodeExecutionException($"HTTP {status} {response.ReasonPhrase} from {Url}")
            {
                Retryable = status >= 500 || status == 429,
            };
        }
        else
        {
            Error = new HttpErrorData(status, response.ReasonPhrase ?? "", body);
        }
    }

    private static JsonNode? ParseBody(string text, string? mediaType)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        if (mediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true)
        {
            try
            {
                return JsonNode.Parse(text);
            }
            catch (System.Text.Json.JsonException)
            {
                // Fall through and return the raw text.
            }
        }

        return JsonValue.Create(text);
    }
}

[Node("text.template", "Template", Category = "Text", Icon = "text",
      Description = "Fills {{field}} placeholders from the data object.")]
public sealed partial class TemplateNode : NodeBase
{
    [Input("Data")]
    public partial JsonObject? Data { get; set; }

    [Input("Template", Required = true), Editor(EditorKind.Multiline)]
    public partial string Template { get; set; }

    [Output("Text")]
    public partial string Text { get; set; }

    public override ValueTask ExecuteAsync(INodeContext context, CancellationToken cancellationToken)
    {
        Text = Placeholder().Replace(Template, match =>
        {
            JsonNode? current = Data;
            foreach (var segment in match.Groups[1].Value.Split('.'))
            {
                current = current is JsonObject o ? o[segment] : null;
            }

            return current is JsonValue v ? v.ToString() : current?.ToJsonString() ?? "";
        });
        return ValueTask.CompletedTask;
    }

    [GeneratedRegex(@"\{\{\s*([\w.]+)\s*\}\}")]
    private static partial Regex Placeholder();
}
