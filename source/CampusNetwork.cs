using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Windows.Networking.Connectivity;

namespace CampusReconnect
{
    internal sealed class CampusNetwork
    {
        internal const string Ssid = "CMCC-EDU";
        internal const string NcsiLog = "Microsoft-Windows-NCSI/Operational";
        internal readonly Guid AdapterId;
        internal readonly IPAddress Address;

        private CampusNetwork(Guid adapterId, IPAddress address)
        {
            AdapterId = adapterId;
            Address = address;
        }

        internal static CampusNetwork Find()
        {
            var adapters = NetworkInterface.GetAllNetworkInterfaces();
            foreach (var profile in NetworkInformation.GetConnectionProfiles())
            {
                if (!profile.IsWlanConnectionProfile || profile.NetworkAdapter == null ||
                    profile.WlanConnectionProfileDetails.GetConnectedSsid() != Ssid)
                    continue;

                Guid id = profile.NetworkAdapter.NetworkAdapterId;
                var adapter = adapters.FirstOrDefault(item =>
                {
                    Guid interfaceId;
                    return item.OperationalStatus == OperationalStatus.Up &&
                           Guid.TryParse(item.Id, out interfaceId) && interfaceId == id;
                });
                if (adapter == null)
                    continue;
                var address = adapter.GetIPProperties().UnicastAddresses
                    .Where(item => item.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Preferred)
                    .Select(item => item.Address).FirstOrDefault(IsUsableAddress);
                if (address != null)
                    return new CampusNetwork(id, address);
            }
            return null;
        }

        private static bool IsUsableAddress(IPAddress address)
        {
            if (address.AddressFamily != AddressFamily.InterNetwork ||
                address.Equals(IPAddress.Any) || IPAddress.IsLoopback(address))
                return false;
            var bytes = address.GetAddressBytes();
            return bytes[0] != 169 || bytes[1] != 254;
        }

        internal static CampusNetwork WaitForAddress(bool wait)
        {
            var elapsed = Stopwatch.StartNew();
            do
            {
                var network = Find();
                if (network != null || !wait || elapsed.ElapsedMilliseconds >= 8000)
                    return network;
                Thread.Sleep(1000);
            } while (true);
        }

        internal bool IsCurrent()
        {
            var current = Find();
            return current != null && AdapterId == current.AdapterId && Address.Equals(current.Address);
        }

        internal bool HasRecentPortalEvent()
        {
            try
            {
                const string filter = "*[System[EventID=4042 and TimeCreated[timediff(@SystemTime) <= 45000]]]";
                var query = new EventLogQuery(NcsiLog, PathType.LogName, filter) { ReverseDirection = true };
                using (var reader = new EventLogReader(query))
                {
                    for (int i = 0; i < 50; i++)
                    {
                        using (var entry = reader.ReadEvent())
                        {
                            if (entry == null)
                                break;
                            var document = System.Xml.Linq.XDocument.Parse(entry.ToXml());
                            var eventNamespace = document.Root.Name.Namespace;
                            var data = document.Root.Element(eventNamespace + "EventData");
                            if (data == null)
                                continue;
                            var fields = data.Elements(eventNamespace + "Data").ToDictionary(
                                element => (string)element.Attribute("Name"), element => element.Value);
                            string adapter;
                            string family;
                            string reason;
                            Guid id;
                            if (fields.TryGetValue("InterfaceGuid", out adapter) && Guid.TryParse(adapter, out id) &&
                                id == AdapterId && fields.TryGetValue("Family", out family) && family == "0")
                                return fields.TryGetValue("CapabilityChangeReason", out reason) && reason == "7";
                        }
                    }
                }
            }
            catch (EventLogException) { }
            catch (UnauthorizedAccessException) { }
            return false;
        }
    }

    internal sealed class PortalForm
    {
        internal Uri Action;
        internal string Endpoint;
        internal List<KeyValuePair<string, string>> Fields;
    }

    internal sealed class CampusPortal : IDisposable
    {
        internal const string Host = "wlan.jsyd139.com";
        internal const string LoginPath = "/authServlet";
        private const string FramePath = "/style/default_szlan/index.jsp";
        private const string ScriptPath = "/js/main_cm.js";
        private static readonly Uri ProbeUrl = new Uri("http://www.msftconnecttest.com/connecttest.txt");
        private static readonly string[] LegacyEndpoints = { "211.138.195.31", "211.138.195.124" };
        private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);
        private static readonly Regex Tags = new Regex(
            @"<!--(?:(?!-->).)*-->|<(?<end>/)?(?<tag>[a-z][a-z0-9:-]*)\b(?<attributes>(?:[^>""']|""[^""]*""|'[^']*')*)>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant, MatchTimeout);
        private static readonly Regex Attributes = new Regex(
            @"(?<name>[^\s=/<>'""]+)(?:\s*=\s*(?:""(?<value>[^""]*)""|'(?<value>[^']*)'|(?<value>[^\s>]+)))?",
            RegexOptions.CultureInvariant, MatchTimeout);

        private readonly IPAddress address;
        private readonly string connectionGroup = Guid.NewGuid().ToString("N");
        private readonly HashSet<ServicePoint> servicePoints = new HashSet<ServicePoint>();
        private CookieContainer cookies = new CookieContainer();

        internal CampusPortal(IPAddress address)
        {
            this.address = address;
        }

        internal bool Probe(out Uri redirect)
        {
            redirect = null;
            using (var response = Request(ProbeUrl, null, null))
            {
                string location = response.Headers[HttpResponseHeader.Location];
                if (IsRedirect(response.StatusCode) && !String.IsNullOrWhiteSpace(location))
                    Uri.TryCreate(ProbeUrl, location, out redirect);
                return response.StatusCode == HttpStatusCode.OK &&
                    ReadBody(response, 128).Trim() == "Microsoft Connect Test";
            }
        }

        internal static bool IsPortal(Uri url, bool secure = false)
        {
            return url != null && url.IsAbsoluteUri && url.Host == Host && url.IsDefaultPort &&
                url.UserInfo.Length == 0 && (url.Scheme == "https" || (!secure && url.Scheme == "http"));
        }

        internal Uri KnownLanding()
        {
            return new Uri("http://" + Host + "/?wlanuserip=" + address +
                "&wlanacname=0011.0519.250.00&ssid=CMCC-JSLAN");
        }

        internal PortalForm ReadForm(Uri redirect)
        {
            if (!IsPortal(redirect))
                throw new InvalidDataException("Unexpected portal destination.");

            try
            {
                var https = new UriBuilder(redirect) { Scheme = "https", Port = -1 }.Uri;
                return ReadFormAt(https, true, null);
            }
            catch (Exception error)
            {
                if (!IsRequestFailure(error) || redirect.Scheme != "http")
                    throw;
                return ReadLegacyForm(redirect);
            }
        }

        internal PortalForm ReadLegacyForm(Uri target)
        {
            Exception lastError = null;
            foreach (string endpoint in LegacyEndpoints)
            {
                cookies = new CookieContainer();
                try
                {
                    return ReadFormAt(target, false, endpoint);
                }
                catch (Exception error)
                {
                    if (!IsRequestFailure(error))
                        throw;
                    lastError = error;
                }
            }
            throw new InvalidDataException("The campus portal could not be verified.", lastError);
        }

        private PortalForm ReadFormAt(Uri url, bool secure, string endpoint)
        {
            var html = ReadDocument(ref url, secure, endpoint);
            var page = ParsePage(html);
            if (!String.IsNullOrEmpty(page.Frame))
            {
                url = new Uri(url, page.Frame);
                html = ReadDocument(ref url, secure, endpoint);
                page = ParsePage(html);
            }

            var matches = new List<PortalForm>();
            foreach (var form in page.Forms)
            {
                if (!String.Equals(Attribute(form.Attributes, "method"), "post", StringComparison.OrdinalIgnoreCase))
                    continue;
                var actionValue = Attribute(form.Attributes, "action");
                Uri action = new Uri(url, actionValue);
                if (actionValue.Length == 0 && url.AbsolutePath == FramePath &&
                    Attribute(form.Attributes, "id") == "form1" &&
                    Attribute(form.Attributes, "onsubmit") == "return staticLoginForLan();")
                {
                    var script = page.Scripts.Select(src => new Uri(url, src))
                        .FirstOrDefault(src => IsPortal(src, secure) && src.AbsolutePath == ScriptPath);
                    if (script == null)
                        continue;
                    string body = ReadDocument(ref script, secure, endpoint);
                    var function = Regex.Match(body,
                        @"function\s+staticLoginForLan\s*\([^)]*\)\s*\{(.*?)(?=\bfunction\s+|\z)",
                        RegexOptions.Singleline, MatchTimeout);
                    if (!function.Success || !Regex.IsMatch(function.Groups[1].Value,
                        @"document\.forms\[0\]\.action\s*=\s*[""']/authServlet[""']",
                        RegexOptions.None, MatchTimeout))
                        continue;
                    action = new Uri(url, LoginPath);
                }
                if (!IsPortal(action, secure) || action.AbsolutePath != LoginPath || action.Query.Length != 0)
                    continue;

                var fields = new List<KeyValuePair<string, string>>();
                var accountFields = new HashSet<string>(StringComparer.Ordinal);
                bool unexpected = false;
                foreach (var input in form.Inputs)
                {
                    string name = Attribute(input, "name");
                    string type = Attribute(input, "type").ToLowerInvariant();
                    if (name.Length == 0 || input.ContainsKey("disabled"))
                        continue;
                    if (name == "UserName" && (type == "" || type == "txt" || type == "text" || type == "tel"))
                        unexpected |= !accountFields.Add(name);
                    else if (name == "PassWord" && type == "password")
                        unexpected |= !accountFields.Add(name);
                    else if (type == "hidden" && name != "UserName" && name != "PassWord")
                        fields.Add(new KeyValuePair<string, string>(name, Attribute(input, "value")));
                    else if (type != "submit" && type != "button" && type != "reset" &&
                             type != "checkbox" && type != "radio" && type != "image")
                        unexpected = true;
                }
                if (!unexpected && accountFields.Count == 2 &&
                    fields.Any(field => field.Key == "paramStr" && field.Value.Length != 0) &&
                    fields.Any(field => field.Key == "serviceType" && field.Value == "301"))
                    matches.Add(new PortalForm { Action = action, Fields = fields, Endpoint = endpoint });
            }
            if (matches.Count != 1)
                throw new InvalidDataException("The expected campus login form was not found.");
            return matches[0];
        }

        internal void Submit(PortalForm form, string account, string password)
        {
            if (!IsPortal(form.Action, form.Endpoint == null) || form.Action.AbsolutePath != LoginPath)
                throw new InvalidDataException("Unexpected login destination.");

            var fields = form.Fields.Where(field => field.Key != "isCookie" && field.Key != "cookieType")
                .Concat(new[] {
                    new KeyValuePair<string, string>("isCookie", "false"),
                    new KeyValuePair<string, string>("cookieType", "-1"),
                    new KeyValuePair<string, string>("UserName", account),
                    new KeyValuePair<string, string>("PassWord", password)
                });
            string body = String.Join("&", fields.Select(field =>
                WebUtility.UrlEncode(field.Key) + "=" + WebUtility.UrlEncode(field.Value)));
            using (Request(form.Action, form.Endpoint, Encoding.UTF8.GetBytes(body))) { }
        }

        private string ReadDocument(ref Uri url, bool secure, string endpoint)
        {
            for (int i = 0; i < 4; i++)
            {
                if (!IsPortal(url, secure))
                    throw new InvalidDataException("Unexpected portal redirect.");
                using (var response = Request(url, endpoint, null))
                {
                    if (IsRedirect(response.StatusCode))
                    {
                        string next = response.Headers[HttpResponseHeader.Location];
                        if (String.IsNullOrEmpty(next))
                            break;
                        url = new Uri(url, next);
                        continue;
                    }
                    if (response.StatusCode != HttpStatusCode.OK)
                        throw new InvalidDataException("Portal returned a non-success response.");
                    return ReadBody(response, 256 * 1024);
                }
            }
            throw new InvalidDataException("Portal redirect did not reach a form.");
        }

        private HttpWebResponse Request(Uri url, string endpoint, byte[] body)
        {
            Uri destination = url;
            if (endpoint != null)
            {
                if (url.Scheme != "http" || !IsPortal(url) || !LegacyEndpoints.Contains(endpoint))
                    throw new InvalidDataException("Unexpected legacy portal address.");
                destination = new UriBuilder(url) { Host = endpoint }.Uri;
            }
            var request = (HttpWebRequest)WebRequest.Create(destination);
            request.Proxy = null;
            request.AllowAutoRedirect = false;
            request.Timeout = 6000;
            request.ReadWriteTimeout = 6000;
            request.KeepAlive = false;
            request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            request.ConnectionGroupName = connectionGroup;
            request.CookieContainer = cookies;
            if (endpoint != null)
                request.Host = Host;
            var point = request.ServicePoint;
            servicePoints.Add(point);
            point.BindIPEndPointDelegate = (servicePoint, remote, retry) =>
            {
                if (remote.AddressFamily != AddressFamily.InterNetwork || retry > 0)
                    throw new IOException("Could not bind the Wi-Fi IPv4 address.");
                return new IPEndPoint(address, 0);
            };
            if (body != null)
            {
                request.Method = "POST";
                request.ContentType = "application/x-www-form-urlencoded";
                request.ContentLength = body.Length;
                using (var stream = request.GetRequestStream())
                    stream.Write(body, 0, body.Length);
            }
            try
            {
                return (HttpWebResponse)request.GetResponse();
            }
            catch (WebException error)
            {
                if (error.Response == null)
                    throw;
                return (HttpWebResponse)error.Response;
            }
        }

        private static bool IsRedirect(HttpStatusCode status)
        {
            int code = (int)status;
            return code == 301 || code == 302 || code == 303 || code == 307 || code == 308;
        }

        private static string ReadBody(HttpWebResponse response, int limit)
        {
            using (var input = response.GetResponseStream())
            using (var bytes = new MemoryStream())
            {
                var buffer = new byte[8192];
                var deadline = Stopwatch.StartNew();
                int length;
                while ((length = input.Read(buffer, 0, Math.Min(buffer.Length, limit + 1 - (int)bytes.Length))) != 0)
                {
                    bytes.Write(buffer, 0, length);
                    if (bytes.Length > limit || deadline.ElapsedMilliseconds > 6000)
                        throw new InvalidDataException("Unexpected response size or duration.");
                }
                Encoding encoding = Encoding.UTF8;
                if (!String.IsNullOrWhiteSpace(response.ContentType) &&
                    response.ContentType.IndexOf("charset=", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    try { encoding = Encoding.GetEncoding(response.CharacterSet); }
                    catch (ArgumentException) { }
                }
                return encoding.GetString(bytes.ToArray()).TrimStart('\uFEFF');
            }
        }

        private sealed class HtmlForm
        {
            internal Dictionary<string, string> Attributes;
            internal readonly List<Dictionary<string, string>> Inputs = new List<Dictionary<string, string>>();
        }

        private sealed class HtmlPage
        {
            internal string Frame;
            internal readonly List<string> Scripts = new List<string>();
            internal readonly List<HtmlForm> Forms = new List<HtmlForm>();
        }

        private static HtmlPage ParsePage(string html)
        {
            var page = new HtmlPage();
            HtmlForm current = null;
            string rawText = null;
            foreach (Match tag in Tags.Matches(html))
            {
                string name = tag.Groups["tag"].Value.ToLowerInvariant();
                bool end = tag.Groups["end"].Success;
                if (rawText != null)
                {
                    if (end && name == rawText)
                        rawText = null;
                    continue;
                }
                if (end)
                {
                    if (name == "form")
                        current = null;
                    continue;
                }
                if (name == "")
                    continue;
                var attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (Match attribute in Attributes.Matches(tag.Groups["attributes"].Value))
                    attributes[attribute.Groups["name"].Value] = WebUtility.HtmlDecode(attribute.Groups["value"].Value);
                if (name == "script")
                {
                    if (attributes.ContainsKey("src"))
                        page.Scripts.Add(attributes["src"]);
                    rawText = name;
                }
                else if (name == "style" || name == "textarea")
                    rawText = name;
                else if ((name == "frame" || name == "iframe") && Attribute(attributes, "name") == "mainFrame")
                    page.Frame = Attribute(attributes, "src");
                else if (name == "form")
                {
                    current = new HtmlForm { Attributes = attributes };
                    page.Forms.Add(current);
                }
                else if (name == "input" && current != null)
                    current.Inputs.Add(attributes);
            }
            return page;
        }

        private static string Attribute(Dictionary<string, string> attributes, string name)
        {
            string value;
            return attributes.TryGetValue(name, out value) ? value : "";
        }

        internal static bool IsRequestFailure(Exception error)
        {
            return error is IOException || error is WebException || error is FormatException ||
                error is RegexMatchTimeoutException || error is InvalidDataException;
        }

        public void Dispose()
        {
            foreach (var point in servicePoints)
                point.CloseConnectionGroup(connectionGroup);
        }
    }
}
