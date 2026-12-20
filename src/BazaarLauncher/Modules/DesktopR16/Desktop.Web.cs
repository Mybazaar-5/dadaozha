using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BazaarLauncher.Core;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace BazaarLauncher.Modules.DesktopR16;

internal sealed partial class Desktop
{
    readonly object _webLock = new object();
    TcpListener listener;
    CancellationTokenSource _webCts;
    readonly string prefix = "/" + Guid.NewGuid().ToString("N") + "/";
    string endpoint;
    HashSet<string> reports = new HashSet<string>();
    JObject snapshot;
    static readonly SemaphoreSlim slots = new SemaphoreSlim(24);

    void StopWeb()
    {
        TcpListener old;
        CancellationTokenSource oldCts;
        lock (_webLock)
        {
            old = listener;
            listener = null;
            oldCts = _webCts;
            _webCts = null;
        }
        try { oldCts?.Cancel(); } catch { }
        try { oldCts?.Dispose(); } catch { }
        if (old != null)
        {
            try { old.Stop(); } catch { }
            try { old.Server?.Close(); } catch { }
        }
    }

    void OpenTools(int tab)
    {
        if (cards == null) return;
        string url;
        lock (_webLock)
        {
            if (listener == null)
            {
                TcpListener server = new TcpListener(IPAddress.Loopback, 49777);
                try
                {
                    server.Start();
                }
                catch (SocketException)
                {
                    try { server.Stop(); } catch { }
                    try { server.Server?.Close(); } catch { }
                    server = new TcpListener(IPAddress.Loopback, 0);
                    server.Start();
                }
                var cts = new CancellationTokenSource();
                listener = server;
                _webCts = cts;
                endpoint = "127.0.0.1:" + ((IPEndPoint)server.LocalEndpoint).Port;
                _ = Task.Run(() => Run(server, cts.Token));
            }
            url = "http://" + endpoint + prefix + "index.html#" + tab;
        }
        Application.OpenURL(url);
    }

    async Task Run(TcpListener server, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && listener == server)
            {
                TcpClient c;
                try
                {
                    c = await server.AcceptTcpClientAsync().ConfigureAwait(false);
                }
                catch
                {
                    break;
                }
                if (ct.IsCancellationRequested || listener != server)
                {
                    try { c.Close(); } catch { }
                    break;
                }
                bool acquired = false;
                try
                {
                    acquired = await slots.WaitAsync(3000, ct).ConfigureAwait(false);
                }
                catch
                {
                    acquired = false;
                }
                if (!acquired)
                {
                    try { c.Close(); } catch { }
                    continue;
                }
                _ = Task.Run(() =>
                {
                    try
                    {
                        using (c)
                        {
                            c.NoDelay = true;
                            Serve(c);
                        }
                    }
                    catch { }
                    finally
                    {
                        slots.Release();
                    }
                });
            }
        }
        finally
        {
            lock (_webLock)
            {
                if (listener == server) listener = null;
            }
            try { server.Stop(); } catch { }
            try { server.Server?.Close(); } catch { }
        }
    }

    void Serve(TcpClient c)
    {
        c.ReceiveTimeout = 3500;
        c.SendTimeout = 8000;
        using var s = c.GetStream();
        var b = new byte[8192];
        int n = 0;
        string header = "";
        while (n < b.Length)
        {
            int len = s.Read(b, n, b.Length - n);
            if (len == 0) return;
            n += len;
            header = Encoding.ASCII.GetString(b, 0, n);
            if (header.Contains("\r\n\r\n")) break;
        }
        var lines = header.Split(new[] { "\r\n" }, StringSplitOptions.None);
        var a = lines[0].Split(' ');
        if (a.Length != 3 || a[0] != "GET" || !a[1].StartsWith(prefix, StringComparison.Ordinal) || !lines.Any(l => l.Equals("Host: " + endpoint, StringComparison.OrdinalIgnoreCase))) return;
        var parts = a[1].Substring(prefix.Length).Split('?');
        var key = parts[0];
        var id = parts.Length > 1 && parts[1].StartsWith("id=") ? parts[1].Substring(3) : "";
        byte[] bytes = null;
        string type = "application/json";
        bool asset = false;
        if (key == "index.html" || key == "db9.js" || key == "tools9.js" || Regex.IsMatch(key, @"^images/\d{1,5}\.webp$"))
        {
            type = key.EndsWith("html") ? "text/html" : key.EndsWith("js") ? "application/javascript" : "image/webp";
            asset = true;
            bytes = Asset(key);
        }
        else if (new[] { "init", "history", "report", "sim" }.Contains(key))
        {
            var task = Query(key, id);
            if (task.Wait(9000) && task.Result != null) bytes = Encoding.UTF8.GetBytes(task.Result.ToString(Formatting.None));
        }
        var status = bytes == null ? "404 Not Found" : "200 OK";
        bytes ??= Array.Empty<byte>();
        var head = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + "\r\nContent-Type: " + type + "; charset=utf-8\r\nContent-Length: " + bytes.Length + "\r\nX-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer\r\nX-Frame-Options: DENY\r\nCache-Control: " + (asset ? "private, max-age=3600" : "no-store") + "\r\nConnection: close\r\n\r\n");
        s.Write(head, 0, head.Length);
        s.Write(bytes, 0, bytes.Length);
    }

    static async Task<JObject> Api(string path, object body = null, Action<int> failure = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(HttpClientHub.ShutdownToken);
        timeout.CancelAfter(6500);
        var result = body == null
            ? await NameAuth.GetJsonAsync(path, timeout.Token).ConfigureAwait(false)
            : await NameAuth.PostJsonAsync(path, body, timeout.Token).ConfigureAwait(false);
        if (!result.Ok)
        {
            failure?.Invoke(result.StatusCode);
            return null;
        }
        return string.IsNullOrWhiteSpace(result.Body) ? null : JObject.Parse(result.Body);
    }

    JObject Bundle(JObject state)
    {
        var res = new JObject();
        var bag = new Bag(state);
        var specs = new JObject();
        if (events != null)
        {
            foreach (var pair in events)
            {
                if (!(pair.Value is JArray r) || r.Count < 12) continue;
                var m = r[11];
                var statuses = new JArray();
                foreach (var checks in m[3]) statuses.Add(bag.valid ? bag.Status(checks) : 1);
                specs[pair.Key] = new JArray(m[0], statuses, m[1], m[2]);
            }
        }
        res["rules11"] = specs;
        res["liveRules15"] = bag.valid;
        if (bag.valid)
        {
            foreach (var k in new[] { "day", "hero", "candidates", "fingerprint" }) res[k] = state[k];
            res["stash"] = state["stashDigest"];
            res["cards"] = state["board"]?["cards"];
        }
        res["last"] = lastId;
        res["tier"] = lastTier;
        return res;
    }

    async Task<JObject> Query(string op, string id, Action<int> failure = null)
    {
        try
        {
            if (op == "init")
            {
                JObject state = null;
                try { state = await Api("/api/advisor/state").ConfigureAwait(false); } catch { }
                return snapshot = Bundle(state ?? new JObject());
            }
            if (op == "history")
            {
                var v = await Api("/api/runs/reports/mine?limit=60", null, failure).ConfigureAwait(false);
                reports = new HashSet<string>(Rows(v?["runs"]).Select(x => Str(x["runId"])));
                return v;
            }
            if (op == "report" && Regex.IsMatch(id, "^[a-zA-Z0-9_-]{1,120}$") && reports.Contains(id))
                return await Api("/api/runs/" + id + "/report", null, failure).ConfigureAwait(false);
            if (op == "sim" && Regex.IsMatch(id, "^[0-9]{1,4}(_[0-9]{1,4})?$"))
            {
                var snap = snapshot;
                if (snap == null) return null;
                var p = id.Split('_');
                var item = snap["candidates"]?[int.Parse(p[0])];
                if (item == null) return null;
                string kind = Str(item["candidateType"]);
                if (kind != "UpgradeFuse" && kind != "UpgradePedestal") return null;
                var body = new JObject { { "candidateInstanceId", item["instanceId"] }, { "candidateType", kind }, { "horizonSec", 30 } };
                if (p.Length == 2 && kind == "UpgradePedestal")
                {
                    var card = snap["cards"]?[int.Parse(p[1])];
                    if (card == null || (bool?)card["isSkill"] == true) return null;
                    body["targetInstanceId"] = card["instanceId"];
                }
                return await Api("/api/advisor/preview", body).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            Error(ex);
        }
        return null;
    }
}
