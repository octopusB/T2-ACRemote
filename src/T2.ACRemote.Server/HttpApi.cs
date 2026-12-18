using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using T2.ACRemote.Common;

namespace T2.ACRemote.Server
{
    public sealed class HttpApi
    {
        private readonly BridgeRegistry _registry;
        private readonly FlightLinkageService _flightLinkage;
        private readonly BridgeRestartService _restartService;
        private readonly BridgeRuntimeService _runtimeService;
        private readonly HttpListener _listener = new HttpListener();
        private readonly string _apiKey;
        private readonly HashSet<string> _allowedOrigins;
        private readonly int _defaultLease;
        private Thread _thread;

        public HttpApi(BridgeRegistry registry, FlightLinkageService flightLinkage, BridgeRestartService restartService, BridgeRuntimeService runtimeService, string prefix, string apiKey, string allowedOrigins, int defaultLease)
        {
            _registry = registry;
            _flightLinkage = flightLinkage;
            _restartService = restartService;
            _runtimeService = runtimeService;
            _apiKey = apiKey;
            _allowedOrigins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var origin in (allowedOrigins ?? string.Empty).Split(','))
            {
                var value = origin.Trim().TrimEnd('/');
                if (value.Length > 0) _allowedOrigins.Add(value);
            }
            _defaultLease = defaultLease;
            _listener.Prefixes.Add(prefix);
        }

        public void Start()
        {
            _listener.Start();
            _thread = new Thread(Listen) { IsBackground = true };
            _thread.Start();
        }

        public void Stop() { try { _listener.Stop(); } catch { } }

        private void Listen()
        {
            while (_listener.IsListening)
            {
                try { var context = _listener.GetContext(); ThreadPool.QueueUserWorkItem(_ => Handle(context)); }
                catch (HttpListenerException) { if (_listener.IsListening) throw; }
            }
        }

        private void Handle(HttpListenerContext context)
        {
            try
            {
                ApplyCors(context);
                if (context.Request.HttpMethod == "OPTIONS")
                {
                    Write(context, 204, "text/plain; charset=utf-8", string.Empty);
                    return;
                }
                var path = context.Request.Url.AbsolutePath.Trim('/');
                if (path.Length == 0 && context.Request.HttpMethod == "GET")
                {
                    WriteJson(context, 200, new ApiResponse { Success = true, Message = "T2 ACRemote Server API" });
                    return;
                }
                if (!SecureEquals(context.Request.Headers["X-Api-Key"], _apiKey))
                {
                    WriteJson(context, 401, new ApiResponse { Success = false, Message = "API key 无效。" });
                    return;
                }
                if (path.Equals("api/bridges", StringComparison.OrdinalIgnoreCase) && context.Request.HttpMethod == "GET")
                {
                    var statuses = _registry.Statuses(); _restartService.Enrich(statuses);
                    WriteJson(context, 200, statuses);
                    return;
                }
                if (path.Equals("api/restarts", StringComparison.OrdinalIgnoreCase) && context.Request.HttpMethod == "GET")
                {
                    WriteJson(context, 200, _restartService.Snapshot());
                    return;
                }
                if (path.Equals("api/runtime-statistics", StringComparison.OrdinalIgnoreCase) && context.Request.HttpMethod == "GET")
                {
                    WriteJson(context, 200, _runtimeService.Statistics(DateTime.UtcNow));
                    return;
                }
                if (path.Equals("api/restarts/automatic/enable", StringComparison.OrdinalIgnoreCase) && context.Request.HttpMethod == "POST")
                {
                    _restartService.SetAutomaticEnabled(true); WriteJson(context, 200, _restartService.Snapshot()); return;
                }
                if (path.Equals("api/restarts/automatic/disable", StringComparison.OrdinalIgnoreCase) && context.Request.HttpMethod == "POST")
                {
                    _restartService.SetAutomaticEnabled(false); WriteJson(context, 200, _restartService.Snapshot()); return;
                }
                if (path.Equals("api/flights", StringComparison.OrdinalIgnoreCase) && context.Request.HttpMethod == "GET")
                {
                    int page, pageSize;
                    if (!int.TryParse(context.Request.QueryString["page"], out page)) page = 1;
                    if (!int.TryParse(context.Request.QueryString["pageSize"], out pageSize)) pageSize = 50;
                    WriteJson(context, 200, _flightLinkage.FlightsPage(context.Request.QueryString["stand"], page, pageSize, DateTime.UtcNow));
                    return;
                }
                if (path.Equals("api/flight-linkage", StringComparison.OrdinalIgnoreCase) && context.Request.HttpMethod == "GET")
                {
                    WriteJson(context, 200, _flightLinkage.Snapshot());
                    return;
                }
                if (path.Equals("api/flight-linkage/settings", StringComparison.OrdinalIgnoreCase) && context.Request.HttpMethod == "POST")
                {
                    var update = ReadJson<FlightLinkageSettingsUpdate>(context);
                    _flightLinkage.UpdateSettings(update.StartBeforeMinutes, update.StopAfterMinutes);
                    WriteJson(context, 200, _flightLinkage.Settings());
                    return;
                }
                if (path.Equals("api/flight-linkage/all/enable", StringComparison.OrdinalIgnoreCase) && context.Request.HttpMethod == "POST")
                {
                    _flightLinkage.SetAllBridgesEnabled(true);
                    WriteJson(context, 200, _flightLinkage.Snapshot());
                    return;
                }
                if (path.Equals("api/flight-linkage/all/disable", StringComparison.OrdinalIgnoreCase) && context.Request.HttpMethod == "POST")
                {
                    _flightLinkage.SetAllBridgesEnabled(false);
                    WriteJson(context, 200, _flightLinkage.Snapshot());
                    return;
                }

                var parts = path.Split('/');
                if (parts.Length == 3 && parts[0] == "api" && parts[1] == "bridges" && context.Request.HttpMethod == "GET")
                {
                    var session = _registry.Get(Uri.UnescapeDataString(parts[2]));
                    if (session == null) { WriteJson(context, 404, new ApiResponse { Success = false, Message = "工控机不在线。" }); return; }
                    WriteJson(context, 200, session.LastStatus);
                    return;
                }
                if (parts.Length == 5 && parts[0] == "api" && parts[1] == "bridges" && parts[3] == "flight-linkage" && context.Request.HttpMethod == "POST")
                {
                    var bridgeId = Uri.UnescapeDataString(parts[2]);
                    if (!_registry.BridgeIds().Contains(bridgeId, StringComparer.OrdinalIgnoreCase)) { WriteJson(context, 404, new ApiResponse { Success = false, Message = "数据库中没有该桥配置。" }); return; }
                    if (parts[4] == "enable") _flightLinkage.SetBridgeEnabled(bridgeId, true);
                    else if (parts[4] == "disable") _flightLinkage.SetBridgeEnabled(bridgeId, false);
                    else { WriteJson(context, 404, new ApiResponse { Success = false, Message = "未知航班联动操作。" }); return; }
                    WriteJson(context, 200, _flightLinkage.Snapshot());
                    return;
                }
                if (parts.Length == 5 && parts[0] == "api" && parts[1] == "bridges" && parts[3] == "air-conditioner" && context.Request.HttpMethod == "POST")
                {
                    var session = _registry.Get(Uri.UnescapeDataString(parts[2]));
                    if (session == null) { WriteJson(context, 404, new ApiResponse { Success = false, Message = "工控机不在线。" }); return; }

                    ControlMode mode;
                    if (parts[4] == "start") mode = ControlMode.RemoteStart;
                    else if (parts[4] == "stop") mode = ControlMode.RemoteStop;
                    else if (parts[4] == "release") mode = ControlMode.Release;
                    else { WriteJson(context, 404, new ApiResponse { Success = false, Message = "未知操作。" }); return; }

                    var lease = _defaultLease;
                    int supplied;
                    if (int.TryParse(context.Request.QueryString["leaseSeconds"], out supplied)) lease = supplied;
                    if (mode == ControlMode.RemoteStop)
                        _runtimeService.NoteRemoteStop(session.BridgeId, "manual", "用户手动远程关闭廊道空调。", null, DateTime.UtcNow);
                    var result = session.Send(mode, lease, 5000);
                    WriteJson(context, result.Success ? 200 : 409, result);
                    return;
                }
                if (parts.Length == 4 && parts[0] == "api" && parts[1] == "bridges" && parts[3] == "restart" && context.Request.HttpMethod == "POST")
                {
                    try { WriteJson(context, 202, _restartService.RestartManual(Uri.UnescapeDataString(parts[2]))); }
                    catch (InvalidOperationException ex) { WriteJson(context, 409, new ApiResponse { Success = false, Message = ex.Message }); }
                    return;
                }
                WriteJson(context, 404, new ApiResponse { Success = false, Message = "接口不存在。" });
            }
            catch (Exception ex) { WriteJson(context, 500, new ApiResponse { Success = false, Message = ex.Message }); }
        }

        private static void WriteJson<T>(HttpListenerContext context, int code, T value)
        {
            Write(context, code, "application/json; charset=utf-8", Json.Serialize(value));
        }

        private static T ReadJson<T>(HttpListenerContext context)
        {
            using (var reader = new StreamReader(context.Request.InputStream, context.Request.ContentEncoding ?? Encoding.UTF8))
            {
                var json = reader.ReadToEnd();
                if (string.IsNullOrWhiteSpace(json)) throw new InvalidDataException("请求正文不能为空。");
                return Json.Deserialize<T>(json);
            }
        }

        private void ApplyCors(HttpListenerContext context)
        {
            var origin = context.Request.Headers["Origin"];
            if (string.IsNullOrWhiteSpace(origin)) return;
            origin = origin.TrimEnd('/');
            if (!_allowedOrigins.Contains(origin)) return;
            context.Response.Headers["Access-Control-Allow-Origin"] = origin;
            context.Response.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
            context.Response.Headers["Access-Control-Allow-Headers"] = "X-Api-Key, Content-Type";
            if (string.Equals(context.Request.Headers["Access-Control-Request-Private-Network"], "true", StringComparison.OrdinalIgnoreCase))
                context.Response.Headers["Access-Control-Allow-Private-Network"] = "true";
            context.Response.Headers["Access-Control-Max-Age"] = "600";
            context.Response.Headers["Vary"] = "Origin";
        }

        private static void Write(HttpListenerContext context, int code, string contentType, string body)
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            context.Response.StatusCode = code;
            context.Response.ContentType = contentType;
            context.Response.ContentLength64 = bytes.Length;
            using (var output = context.Response.OutputStream) output.Write(bytes, 0, bytes.Length);
        }

        private static bool SecureEquals(string a, string b)
        {
            if (a == null || b == null) return false;
            var diff = a.Length ^ b.Length;
            for (var i = 0; i < Math.Min(a.Length, b.Length); i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }
    }

    [System.Runtime.Serialization.DataContract]
    public sealed class ApiResponse
    {
        [System.Runtime.Serialization.DataMember] public bool Success { get; set; }
        [System.Runtime.Serialization.DataMember] public string Message { get; set; }
    }
}
