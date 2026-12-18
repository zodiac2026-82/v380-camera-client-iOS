using System.Net;
using System.Text;
using System.Xml.Linq;

namespace V380Cameras;

internal static class OnvifProbe
{
    private static readonly XNamespace Wsa = "http://www.w3.org/2005/08/addressing";

    internal static async Task RunAsync(string host, string username, string password,
        Action<string> log, CancellationToken ct)
    {
        using var handler = new HttpClientHandler
        {
            Credentials = new NetworkCredential(username, password),
            PreAuthenticate = false,
            AllowAutoRedirect = false
        };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };
        Uri? device = null;
        (HttpStatusCode StatusCode, string Body)? services = null;
        foreach (var port in new[] { 80, 8899, 8080 })
        {
            var candidate = new UriBuilder(Uri.UriSchemeHttp, host, port, "onvif/device_service").Uri;
            log($"Trying ONVIF device service · {candidate.Host}:{port}");
            try
            {
                services = await SendAsync(http, candidate,
                    "http://www.onvif.org/ver10/device/wsdl/GetServices",
                    Envelope("<tds:GetServices><tds:IncludeCapability>true</tds:IncludeCapability></tds:GetServices>"), ct);
                device = candidate;
                break;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                log($"  Port {port} unavailable · {ex.GetType().Name}");
            }
        }
        if (device == null || services == null)
        {
            log("No ONVIF device service responded on ports 80, 8899, or 8080.");
            return;
        }
        log($"GetServices · HTTP {services.Value.StatusCode}");
        var serviceXml = XDocument.Parse(services.Value.Body);
        var addresses = serviceXml.Descendants().Where(e => e.Name.LocalName == "XAddr")
            .Select(e => e.Value.Trim()).Where(v => Uri.TryCreate(v, UriKind.Absolute, out _))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        log($"Services advertised · {addresses.Length}");
        foreach (var address in addresses) log("  " + address);

        var events = addresses.FirstOrDefault(a => a.Contains("event", StringComparison.OrdinalIgnoreCase));
        if (events == null)
        {
            var capabilities = await SendAsync(http, device,
                "http://www.onvif.org/ver10/device/wsdl/GetCapabilities",
                Envelope("<tds:GetCapabilities><tds:Category>All</tds:Category></tds:GetCapabilities>"), ct);
            log($"GetCapabilities · HTTP {capabilities.StatusCode}");
            var capabilityXml = XDocument.Parse(capabilities.Body);
            events = capabilityXml.Descendants().Where(e => e.Name.LocalName == "XAddr")
                .Select(e => e.Value.Trim()).FirstOrDefault(a => a.Contains("event", StringComparison.OrdinalIgnoreCase));
        }

        if (events == null) { log("Events service was not advertised."); return; }
        var eventUri = new Uri(events, UriKind.Absolute);
        log("Events service · " + eventUri);
        var properties = await SendAsync(http, eventUri,
            "http://www.onvif.org/ver10/events/wsdl/EventPortType/GetEventProperties",
            Envelope("<tev:GetEventProperties />"), ct);
        log($"GetEventProperties · HTTP {properties.StatusCode}");
        var propertyXml = XDocument.Parse(properties.Body);
        var topics = propertyXml.Descendants().Where(e => e.Name.LocalName == "Topic")
            .Select(e => e.Value.Trim()).Where(v => v.Length > 0).Distinct().Take(12).ToArray();
        log(topics.Length == 0 ? "No event topics returned." : "Event topics · " + string.Join(" | ", topics));

        var subscription = await SendAsync(http, eventUri,
            "http://docs.oasis-open.org/wsn/bw-2/CreatePullPointSubscription",
            Envelope("<tev:CreatePullPointSubscription><tev:InitialTerminationTime>PT10M</tev:InitialTerminationTime></tev:CreatePullPointSubscription>"), ct);
        log($"CreatePullPointSubscription · HTTP {subscription.StatusCode}");
        var subscriptionXml = XDocument.Parse(subscription.Body);
        var pullAddress = subscriptionXml.Descendants(Wsa + "Address").Select(e => e.Value.Trim())
            .FirstOrDefault(v => Uri.TryCreate(v, UriKind.Absolute, out _));
        if (pullAddress == null) { log("Subscription created without a PullPoint address."); return; }

        log("PullPoint subscription created.");
        var pull = await SendAsync(http, new Uri(pullAddress),
            "http://www.onvif.org/ver10/events/wsdl/PullPointSubscription/PullMessages",
            Envelope("<tev:PullMessages><tev:Timeout>PT20S</tev:Timeout><tev:MessageLimit>20</tev:MessageLimit></tev:PullMessages>"), ct);
        log($"PullMessages · HTTP {pull.StatusCode}");
        var pullXml = XDocument.Parse(pull.Body);
        var messages = pullXml.Descendants().Where(e => e.Name.LocalName == "NotificationMessage").ToArray();
        log(messages.Length == 0 ? "No ONVIF event received during the wait." : $"ONVIF notifications received · {messages.Length}");
        foreach (var message in messages.Take(5)) log("  " + message.Value.Trim());
    }

    private static async Task<(HttpStatusCode StatusCode, string Body)> SendAsync(HttpClient http, Uri uri,
        string action, string body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, uri);
        request.Headers.TryAddWithoutValidation("SOAPAction", action);
        request.Content = new StringContent(body, Encoding.UTF8, "application/soap+xml");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
        var content = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"ONVIF HTTP {(int)response.StatusCode}");
        return (response.StatusCode, content);
    }

    private static string Envelope(string body)
    {
        string quote = ((char)34).ToString();
        return "<s:Envelope xmlns:s=" + quote + "http://www.w3.org/2003/05/soap-envelope" + quote
            + " xmlns:tds=" + quote + "http://www.onvif.org/ver10/device/wsdl" + quote
            + " xmlns:tev=" + quote + "http://www.onvif.org/ver10/events/wsdl" + quote
            + "><s:Header/><s:Body>" + body + "</s:Body></s:Envelope>";
    }
}
