// Offline checks for the production PIN linking flow. Compile with the Windows sources
// and /main:MusicRoom.PlexPinChecks; no Plex account or network is used.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MusicRoom
{
    internal static class PlexPinChecks
    {
        static int assertions;
        const string Credential = "offline-test-credential";

        static void Check(bool condition, string description)
        {
            assertions++;
            if (!condition) throw new Exception(description);
        }

        sealed class Request
        {
            internal string Method, Url, Client, Product, Accept, Token;
            internal bool NoStore;
            internal Request(HttpRequestMessage request)
            {
                Method = request.Method.Method;
                Url = request.RequestUri.AbsoluteUri;
                Client = Header(request, "X-Plex-Client-Identifier");
                Product = Header(request, "X-Plex-Product");
                Accept = Header(request, "Accept");
                Token = Header(request, "X-Plex-Token");
                NoStore = request.Headers.CacheControl != null && request.Headers.CacheControl.NoStore;
            }
            static string Header(HttpRequestMessage request, string name)
            {
                IEnumerable<string> values;
                return request.Headers.TryGetValues(name, out values) ? String.Join(",", values) : "";
            }
        }

        sealed class Handler : HttpMessageHandler
        {
            internal readonly List<Request> Requests = new List<Request>();
            internal Func<Request, Task<HttpResponseMessage>> Reply;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                var snapshot = new Request(request);
                Requests.Add(snapshot);
                // Some fixtures deliberately finish after cancellation, exercising stale-response guards.
                return Reply(snapshot);
            }
        }

        sealed class Fixture : IDisposable
        {
            internal readonly string Root;
            readonly string basePath;
            internal readonly Handler Http = new Handler();
            internal readonly WindowsMediaService Service;
            internal readonly List<Dictionary<string, object>> States = new List<Dictionary<string, object>>();
            internal Fixture()
            {
                basePath = Path.GetFullPath(Path.Combine(Environment.CurrentDirectory, "build", "pin-checks"));
                Root = Path.Combine(basePath, Guid.NewGuid().ToString("N"));
                Service = new WindowsMediaService(Root, delegate(string name, object state) {
                    if (name == "macPlexState")
                        States.Add(WindowsMediaService.Map(WindowsMediaService.Json().DeserializeObject(
                            WindowsMediaService.Json().Serialize(state))));
                });
                var field = typeof(WindowsMediaService).GetField("http", BindingFlags.Instance | BindingFlags.NonPublic);
                ((HttpClient)field.GetValue(Service)).Dispose();
                field.SetValue(Service, new HttpClient(Http) { Timeout = Timeout.InfiniteTimeSpan });
            }
            internal Dictionary<string, object> Last { get { return States.Last(); } }
            internal string Status { get { return WindowsMediaService.Str(Last, "status"); } }
            internal string Code { get { return WindowsMediaService.Str(Last, "linkCode"); } }
            internal Task Action(string action)
            {
                return Service.Handle(new Dictionary<string, object> { { "action", action } });
            }
            public void Dispose()
            {
                Service.Dispose();
                // Only remove this fixture's fresh, uniquely named child directory.
                if (!Path.GetFullPath(Root).StartsWith(basePath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Unexpected fixture directory.");
                Directory.Delete(Root, true);
            }
        }

        static Task<HttpResponseMessage> Json(string text, HttpStatusCode status = HttpStatusCode.OK)
        {
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") });
        }
        static Task<HttpResponseMessage> Pin(int id, string code)
        {
            return Json("{\"id\":" + id + ",\"code\":\"" + code + "\",\"expiresIn\":30}");
        }
        static Task<HttpResponseMessage> Approved(int id)
        {
            return Json("{\"id\":" + id + ",\"authToken\":\"" + Credential + "\",\"expiresIn\":20}");
        }
        static async Task WaitFor(Func<bool> predicate)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!predicate())
            {
                if (DateTime.UtcNow > deadline) throw new Exception("Timed out waiting for fixture state.");
                await Task.Delay(10);
            }
        }

        static async Task Success()
        {
            using (var f = new Fixture())
            {
                int polls = 0;
                f.Http.Reply = request => request.Method == "POST" ? Pin(42, "A1B2") :
                    request.Url.Contains("/pins/") ? (++polls == 1 ? Json("{\"id\":42,\"authToken\":null,\"expiresIn\":20}") : Approved(42)) : Json("[]");
                var work = f.Action("connect");
                await WaitFor(() => f.Code == "A1B2");
                Check(f.Status == "connecting", "Code must be displayed while connecting.");
                Check(f.Http.Requests[0].Url == "https://plex.tv/api/v2/pins?strong=false", "Creation must request a short PIN.");
                Check(f.Http.Requests[0].Product == "iPlex" && f.Http.Requests[0].Accept == "application/json", "PIN request needs Plex product and JSON headers.");
                await work;
                Check(f.Status == "connected" && f.Code == "", "Approval must connect and remove the code.");
                Check(polls == 2, "A pending response must continue polling.");
                var requests = f.Http.Requests.Where(r => r.Url.Contains("/pins")).ToList();
                Guid client;
                Check(Guid.TryParse(requests[0].Client, out client), "PIN requests need a persistent client identifier.");
                Check(requests.All(r => r.Client == requests[0].Client && r.NoStore && r.Token == ""), "Creation and polling must use the same identifier without account tokens or caching.");
                Check(f.Http.Requests.Last().Token == Credential, "Approved credential must be used to discover servers.");
                var credentialFile = Path.Combine(f.Root, "plex-account.bin");
                if (File.Exists(credentialFile))
                {
                    string saved = Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(credentialFile), null, DataProtectionScope.CurrentUser));
                    Check(saved == Credential, "Approved credential must be stored with Windows account protection.");
                }
                else
                {
                    Check(WindowsMediaService.Str(f.Last, "message").Contains("Windows could not save this sign-in"),
                        "When Windows account protection is unavailable, the connected session must explain its lifetime.");
                }
                Check(!WindowsMediaService.Json().Serialize(f.States).Contains(Credential), "UI state must never contain the account credential.");
            }
        }

        static async Task ExpiredAndRetry(HttpStatusCode status)
        {
            using (var f = new Fixture())
            {
                bool retry = false;
                f.Http.Reply = request => request.Method == "POST" ? Pin(retry ? 44 : 43, retry ? "C3D4" : "EXPR") :
                    request.Url.Contains("/pins/") ? (retry ? Approved(44) : Json("{}", status)) : Json("[]");
                await f.Action("connect");
                Check(f.Status == "error" && f.Code == "", "Expired PIN must remove the code and show a retryable error.");
                Check(WindowsMediaService.Str(f.Last, "message").Contains("expired"), "Expired PIN must explain expiration.");
                Check(!File.Exists(Path.Combine(f.Root, "plex-account.bin")), "Expired PIN must not save credentials.");
                var client = f.Http.Requests[0].Client;
                retry = true;
                await f.Action("connect");
                Check(f.Status == "connected" && f.Code == "", "A new code must work after expiration.");
                Check(f.Http.Requests.All(r => r.Client == client), "Retry must preserve the client identifier.");
            }
        }

        static async Task ExpiredResponse()
        {
            using (var f = new Fixture())
            {
                f.Http.Reply = request => request.Method == "POST" ? Pin(45, "TIME") : Json("{\"id\":45,\"authToken\":null,\"expiresIn\":0}");
                await f.Action("connect");
                Check(f.Status == "error" && f.Code == "", "An expired polling response must stop linking and hide the code.");
                Check(f.Http.Requests.Count == 2, "Expiration must stop polling immediately.");
            }
        }

        static async Task InitiallyExpired()
        {
            using (var f = new Fixture())
            {
                f.Http.Reply = request => Json("{\"id\":49,\"code\":\"DEAD\",\"expiresIn\":0}");
                await f.Action("connect");
                Check(f.Status == "error" && WindowsMediaService.Str(f.Last, "message").Contains("expired"),
                    "A code already expired at creation must report expiration.");
                Check(f.States.All(state => WindowsMediaService.Str(state, "linkCode") == ""),
                    "An initially expired code must never be shown.");
                Check(f.Http.Requests.Count == 1, "An initially expired code must not begin polling.");
            }
        }

        static async Task InvalidCode()
        {
            using (var f = new Fixture())
            {
                f.Http.Reply = request => Pin(46, "old-long-browser-code");
                await f.Action("connect");
                Check(f.Status == "error" && f.Code == "", "An invalid manual code must not be displayed.");
                Check(f.Http.Requests.Count == 1, "An invalid code must not begin polling.");
            }
        }

        static async Task CancelAndReplace(bool duringCreation)
        {
            using (var f = new Fixture())
            {
                var stale = new TaskCompletionSource<HttpResponseMessage>();
                var current = new TaskCompletionSource<HttpResponseMessage>();
                int creates = 0;
                bool oldPollStarted = false, newPollStarted = false;
                f.Http.Reply = request => {
                    if (request.Method == "POST")
                    {
                        creates++;
                        return creates == 1 ? (duringCreation ? stale.Task : Pin(47, "OLD1")) : Pin(48, "NEW2");
                    }
                    if (request.Url.Contains("/pins/47")) { oldPollStarted = true; return stale.Task; }
                    if (request.Url.Contains("/pins/48")) { newPollStarted = true; return current.Task; }
                    return Json("[]");
                };
                var old = f.Action("connect");
                if (!duringCreation) await WaitFor(() => oldPollStarted);
                await f.Action("cancel");
                Check(f.Status == "disconnected" && f.Code == "", "Cancel must immediately hide the code.");
                var replacement = f.Action("connect");
                await WaitFor(() => f.Code == "NEW2");
                stale.SetResult((duringCreation ? Pin(47, "OLD1") : Approved(47)).Result);
                await old;
                Check(f.Status == "connecting" && f.Code == "NEW2", "A canceled response must not overwrite a replacement code.");
                Check(!File.Exists(Path.Combine(f.Root, "plex-account.bin")), "Canceled approval must not save a credential.");
                await WaitFor(() => newPollStarted);
                current.SetResult(Approved(48).Result);
                await replacement;
                Check(f.Status == "connected" && f.Code == "", "Replacement must finish after canceled work exits.");
            }
        }

        // WinForms invokes service actions on a single UI context. Mirror that here,
        // while allowing the HTTP implementation's ConfigureAwait(false) work to run normally.
        sealed class PumpContext : SynchronizationContext
        {
            readonly Queue<Action> queue = new Queue<Action>();
            readonly AutoResetEvent ready = new AutoResetEvent(false);
            public override void Post(SendOrPostCallback callback, object state)
            {
                lock (queue) queue.Enqueue(() => callback(state));
                ready.Set();
            }
            internal void Run(Func<Task> action)
            {
                var previous = Current;
                SetSynchronizationContext(this);
                try
                {
                    var task = action();
                    while (!task.IsCompleted)
                    {
                        Action next = null;
                        lock (queue) if (queue.Count > 0) next = queue.Dequeue();
                        if (next != null) next(); else ready.WaitOne(100);
                    }
                    task.GetAwaiter().GetResult();
                }
                finally { SetSynchronizationContext(previous); ready.Dispose(); }
            }
        }

        static int Main()
        {
            try
            {
                new PumpContext().Run(async delegate {
                    await Success();
                    await ExpiredAndRetry(HttpStatusCode.NotFound);
                    await ExpiredAndRetry(HttpStatusCode.Gone);
                    await ExpiredResponse();
                    await InitiallyExpired();
                    await InvalidCode();
                    await CancelAndReplace(true);
                    await CancelAndReplace(false);
                });
                Console.WriteLine("Plex PIN checks passed: " + assertions + " assertions; no network requests.");
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("Plex PIN check failed: " + error);
                return 1;
            }
        }
    }
}
