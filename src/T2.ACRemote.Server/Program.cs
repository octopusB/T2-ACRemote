using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using T2.ACRemote.Common;

namespace T2.ACRemote.Server
{
    internal static class Program
    {
        private static volatile bool _stopping;
        private static RuntimeSettings _settings;

        private static void Main(string[] args)
        {
            if (RuntimeSettings.WantsHelp(args)) { PrintHelp(); return; }
            _settings = new RuntimeSettings(args, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "BridgeListenPort", "19001" },
                { "HttpPrefix", "http://+:19002/" },
                { "SharedSecret", "CHANGE-THIS-BRIDGE-SHARED-SECRET" },
                { "ApiKey", "CHANGE-THIS-OPERATOR-API-KEY" },
                { "AllowedOrigins", "http://10.1.3.5:8080,http://localhost:8080,http://localhost:18080,http://127.0.0.1:8080,http://127.0.0.1:18080" },
                { "DefaultLeaseSeconds", "300" },
                { "FlightStartBeforeMinutes", "15" },
                { "FlightStopAfterMinutes", "20" },
                { "FlightPollSeconds", "20" },
                { "RestartIntervalHours", "24" },
                { "RestartTimeoutSeconds", "120" },
                { "MongoHost", "10.1.11.102" },
                { "MongoPort", "27017" },
                { "MongoDatabase", "monitor_t2" },
                { "MongoAuthDatabase", "monitor_t2" },
                { "MongoUser", "monitorT2User" },
                { "MongoPassword", "" },
                { "FlightCollection", "coll_flight" },
                { "BridgeConfigCollection", "ac_remote_bridge_config" },
                { "BridgeRestartCollection", "ac_remote_bridge_restart" },
                { "BridgeRuntimeCollection", "ac_remote_bridge_runtime" },
                { "BridgeRuntimeMonthlyCollection", "ac_remote_bridge_runtime_monthly" },
                { "BridgeRuntimeDebounceSeconds", "3" }
            });
            Console.CancelKeyPress += (s, e) => { e.Cancel = true; _stopping = true; };
            var database = MongoConnectionFactory.Create(Get("MongoHost"), GetInt("MongoPort"), Get("MongoDatabase"), Get("MongoAuthDatabase"), Get("MongoUser"), Get("MongoPassword"));
            var bridgeConfigurations = new MongoBridgeConfigurationProvider(database, Get("BridgeConfigCollection"));
            Console.WriteLine("MongoDB 已连接，读取到 {0} 条桥配置。", bridgeConfigurations.GetConfigurations().Count);
            var runtimeStore = new MongoBridgeRuntimeStore(database, Get("BridgeRuntimeCollection"), Get("BridgeRuntimeMonthlyCollection"));
            var runtimeService = new BridgeRuntimeService(runtimeStore, bridgeConfigurations, GetInt("BridgeRuntimeDebounceSeconds"));
            var registry = new BridgeRegistry(bridgeConfigurations, runtimeService);
            var bridgeListener = new TcpListener(IPAddress.Any, GetInt("BridgeListenPort"));
            bridgeListener.Start();
            var acceptThread = new Thread(() => AcceptBridges(bridgeListener, registry)) { IsBackground = true };
            acceptThread.Start();
            IFlightDataProvider flightProvider = new MongoFlightDataProvider(database, Get("FlightCollection"));
            var flightLinkage = new FlightLinkageService(registry, flightProvider, GetInt("FlightStartBeforeMinutes"), GetInt("FlightStopAfterMinutes"), GetInt("FlightPollSeconds"));
            flightLinkage.Start();
            var restartStore = new MongoBridgeRestartStore(database, Get("BridgeRestartCollection"));
            var restartService = new BridgeRestartService(registry, flightLinkage, restartStore, GetInt("RestartIntervalHours"), GetInt("RestartTimeoutSeconds"));
            restartService.Start();
            var api = new HttpApi(registry, flightLinkage, restartService, runtimeService, Get("HttpPrefix"), Get("ApiKey"), Get("AllowedOrigins"), GetInt("DefaultLeaseSeconds"));
            api.Start();
            Console.WriteLine("服务器已启动。工控机端口 {0}，管理地址 {1}", GetInt("BridgeListenPort"), Get("HttpPrefix"));
            while (!_stopping) Thread.Sleep(500);
            api.Stop(); restartService.Stop(); flightLinkage.Stop(); bridgeListener.Stop();
        }

        private static void AcceptBridges(TcpListener listener, BridgeRegistry registry)
        {
            while (!_stopping)
            {
                try
                {
                    var client = listener.AcceptTcpClient();
                    var thread = new Thread(() => HandleBridge(client, registry)) { IsBackground = true };
                    thread.Start();
                }
                catch (SocketException) { if (!_stopping) throw; }
            }
        }

        private static void HandleBridge(TcpClient client, BridgeRegistry registry)
        {
            try
            {
                var channel = new SecureFrameChannel(client.GetStream(), Get("SharedSecret"));
                var envelope = channel.ReadEnvelope();
                if (envelope.Type != MessageTypes.Register) throw new InvalidOperationException("First frame must register the bridge.");
                var registration = SecureFrameChannel.Payload<RegisterMessage>(envelope);
                var endpoint = client.Client.RemoteEndPoint as IPEndPoint;
                var remoteIp = endpoint == null ? string.Empty : MongoBridgeConfigurationProvider.NormalizeIp(endpoint.Address.ToString());
                var configuration = registry.FindConfigurationByIp(remoteIp);
                if (configuration == null) throw new InvalidOperationException("工控机 IP " + remoteIp + " 未在 ac_remote_bridge_config 中配置。");
                var session = new BridgeSession(client, channel, configuration.BridgeId, remoteIp);
                registry.Add(session);
                channel.Write(MessageTypes.Registered, new RegisteredMessage { BridgeId = configuration.BridgeId, StandId = configuration.StandId, TransportMethod = configuration.TransportMethod, SerialPortName = "COM4" });
                Console.WriteLine("{0:O} 工控机上线: {1}，IP {2}，传输方式 {3} ({4})", DateTime.UtcNow, configuration.BridgeId, remoteIp, configuration.TransportMethod, registration.MachineName);
                session.Run(registry);
            }
            catch (Exception ex) { Console.WriteLine("{0:O} 工控机连接失败: {1}", DateTime.UtcNow, ex.Message); try { client.Close(); } catch { } }
        }
        private static string Get(string key) { return _settings.Get(key); }
        private static int GetInt(string key) { return _settings.GetInt(key); }

        private static void PrintHelp()
        {
            Console.WriteLine("T2.ACRemote.Server 单文件版");
            Console.WriteLine("参数格式: --名称=值；也可使用 T2AC_名称 环境变量。");
            Console.WriteLine("示例:");
            Console.WriteLine("  T2.ACRemote.Server.exe --SharedSecret=至少16位密钥 --ApiKey=管理密钥");
            Console.WriteLine("MongoDB 密码建议通过环境变量 T2AC_MONGOPASSWORD 配置。");
            Console.WriteLine("可用参数: BridgeListenPort, HttpPrefix, SharedSecret, ApiKey, AllowedOrigins, DefaultLeaseSeconds, FlightStartBeforeMinutes, FlightStopAfterMinutes, FlightPollSeconds, RestartIntervalHours, RestartTimeoutSeconds, MongoHost, MongoPort, MongoDatabase, MongoAuthDatabase, MongoUser, MongoPassword, FlightCollection, BridgeConfigCollection, BridgeRestartCollection, BridgeRuntimeCollection, BridgeRuntimeMonthlyCollection, BridgeRuntimeDebounceSeconds");
        }
    }
}

