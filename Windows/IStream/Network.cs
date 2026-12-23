using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace IStream.Windows
{
    internal static class BuildInfo
    {
        internal const string Version = "0.2.15";
    }

    internal sealed class Network : IDisposable
    {
        readonly HttpClient client;
        readonly HttpClient authenticated;

        internal Network() : this(new HttpClientHandler(), new HttpClientHandler { AllowAutoRedirect = false }) { }

        internal Network(HttpMessageHandler publicHandler, HttpMessageHandler authenticatedHandler)
        {
            client = new HttpClient(publicHandler) { Timeout = TimeSpan.FromSeconds(18) };
            authenticated = new HttpClient(authenticatedHandler) { Timeout = TimeSpan.FromSeconds(10) };
        }

        public void Dispose()
        {
            client.Dispose();
            authenticated.Dispose();
        }

        internal static Uri WebUri(string value, Uri origin = null)
        {
            Uri uri;
            if (String.IsNullOrWhiteSpace(value) || !(origin == null ? Uri.TryCreate(value, UriKind.Absolute, out uri) :
                Uri.TryCreate(origin, value, out uri))) return null;
            return (uri.Scheme == "https" || uri.Scheme == "http") && !String.IsNullOrEmpty(uri.Host) &&
                String.IsNullOrEmpty(uri.UserInfo) ? uri : null;
        }

        internal static string Escape(string value) { return Uri.EscapeDataString(value ?? ""); }
        internal static string Text(IDictionary<string, object> row, string key)
        {
            object value;
            return row.TryGetValue(key, out value) && value != null ? Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) : "";
        }
        internal static IDictionary<string, object> Object(IDictionary<string, object> row, string key)
        {
            object value;
            return row.TryGetValue(key, out value) && value is IDictionary<string, object>
                ? (IDictionary<string, object>)value : new Dictionary<string, object>();
        }
        internal static IEnumerable<IDictionary<string, object>> Rows(object value)
        {
            var array = value as IList;
            return array == null ? Enumerable.Empty<IDictionary<string, object>>() : array.OfType<IDictionary<string, object>>();
        }
        internal static IEnumerable<IDictionary<string, object>> Rows(IDictionary<string, object> row, string key)
        {
            object value;
            return row.TryGetValue(key, out value) ? Rows(value) : Enumerable.Empty<IDictionary<string, object>>();
        }
        internal static int Number(IDictionary<string, object> row, string key)
        {
            int number;
            return Int32.TryParse(Text(row, key), out number) ? number : 0;
        }

        internal async Task<object> Json(Uri uri, CancellationToken ct, IDictionary<string, string> headers = null, bool post = false, object body = null)
        {
            using (var request = Request(uri, post ? HttpMethod.Post : HttpMethod.Get))
            {
                request.Headers.TryAddWithoutValidation("Accept", "application/json");
                if (body != null)
                    request.Content = new StringContent(new JavaScriptSerializer().Serialize(body),
                        System.Text.Encoding.UTF8, "application/json");
                if (headers != null)
                    foreach (var item in headers) request.Headers.TryAddWithoutValidation(item.Key, item.Value);
                using (var response = await (headers == null ? client : authenticated).SendAsync(request, ct))
                {
                    response.EnsureSuccessStatusCode();
                    return new JavaScriptSerializer { MaxJsonLength = 12 * 1024 * 1024 }
                        .DeserializeObject(await response.Content.ReadAsStringAsync());
                }
            }
        }

        internal async Task<IDictionary<string, object>> Document(string address, CancellationToken ct,
            IDictionary<string, string> headers = null, bool post = false, object body = null)
        {
            var document = await Json(new Uri(address), ct, headers, post, body) as IDictionary<string, object>;
            if (document == null) throw new InvalidDataException("The server returned an invalid response.");
            return document;
        }

        internal async Task<string> Page(string address, CancellationToken ct, Uri referer = null, bool readPrefix = false)
        {
            using (var request = Request(new Uri(address), HttpMethod.Get))
            {
                if (referer != null) request.Headers.Referrer = referer;
                var completion = readPrefix ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead;
                using (var response = await client.SendAsync(request, completion, ct))
                {
                    response.EnsureSuccessStatusCode();
                    if (!readPrefix) return await response.Content.ReadAsStringAsync();
                    using (var input = await response.Content.ReadAsStreamAsync())
                    using (var prefix = new MemoryStream())
                    {
                        var buffer = new byte[4096];
                        while (prefix.Length < 16384)
                        {
                            int read = await input.ReadAsync(buffer, 0, buffer.Length, ct);
                            if (read == 0) break;
                            prefix.Write(buffer, 0, read);
                        }
                        return System.Text.Encoding.UTF8.GetString(prefix.ToArray());
                    }
                }
            }
        }

        internal async Task<byte[]> Image(string address, CancellationToken ct, IDictionary<string, string> headers = null)
        {
            var uri = WebUri(address);
            if (uri == null) return null;
            using (var request = Request(uri, HttpMethod.Get))
            {
                if (headers != null)
                    foreach (var item in headers) request.Headers.TryAddWithoutValidation(item.Key, item.Value);
                using (var response = await (headers == null ? client : authenticated).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct))
                {
                    if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > 8 * 1024 * 1024) return null;
                    using (var input = await response.Content.ReadAsStreamAsync())
                    using (var result = new MemoryStream())
                    {
                        var buffer = new byte[16384];
                        int read;
                        while ((read = await input.ReadAsync(buffer, 0, buffer.Length, ct)) > 0)
                        {
                            if (result.Length + read > 8 * 1024 * 1024) return null;
                            result.Write(buffer, 0, read);
                        }
                        return result.ToArray();
                    }
                }
            }
        }

        static HttpRequestMessage Request(Uri uri, HttpMethod method)
        {
            var request = new HttpRequestMessage(method, uri);
            request.Headers.UserAgent.ParseAdd("iStream/" + BuildInfo.Version);
            return request;
        }

        internal async Task Download(PlaybackSource source, string path, CancellationToken ct)
        {
            using (var request = Request(source.Url, HttpMethod.Get))
            {
                Uri referer = WebUri(source.Referer);
                if (referer != null) request.Headers.Referrer = referer;
                using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct))
                {
                    response.EnsureSuccessStatusCode();
                    if (response.RequestMessage.RequestUri.Scheme != "https" ||
                        (response.Content.Headers.ContentType != null &&
                         response.Content.Headers.ContentType.MediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidDataException("The source did not return a downloadable video.");
                    using (Stream input = await response.Content.ReadAsStreamAsync())
                    using (var output = File.Create(path))
                    {
                        await input.CopyToAsync(output, 65536, ct);
                        if (output.Length == 0 || (response.Content.Headers.ContentLength.HasValue &&
                            output.Length != response.Content.Headers.ContentLength.Value))
                            throw new InvalidDataException("The video download was incomplete.");
                    }
                }
            }
        }
    }
}
