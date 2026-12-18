using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Threading.Tasks;
using T2.ACRemote.Common;

namespace T2.ACRemote.Server
{
    public sealed class BridgeRegistry
    {
        private readonly IBridgeConfigurationProvider _configurations;
        private readonly BridgeRuntimeService _runtimeService;
        private readonly ConcurrentDictionary<string, BridgeSession> _sessions = new ConcurrentDictionary<string, BridgeSession>(StringComparer.OrdinalIgnoreCase);

        public BridgeRegistry(IBridgeConfigurationProvider configurations, BridgeRuntimeService runtimeService = null) { _configurations = configurations; _runtimeService = runtimeService; }
        public void Add(BridgeSession session) { BridgeSession old; if (_sessions.TryGetValue(session.BridgeId, out old)) old.Close(); _sessions[session.BridgeId] = session; }
        public void Remove(BridgeSession session) { BridgeSession current; if (_sessions.TryGetValue(session.BridgeId, out current) && ReferenceEquals(current, session)) _sessions.TryRemove(session.BridgeId, out current); }
        public BridgeSession Get(string id) { BridgeSession result; return _sessions.TryGetValue(id, out result) ? result : null; }
        public BridgeConfiguration FindConfigurationByIp(string ipAddress) { return _configurations.FindByIp(ipAddress); }
        public string GetStandId(string bridgeId) { return _configurations.GetConfigurations().Where(x => string.Equals(x.BridgeId, bridgeId, StringComparison.OrdinalIgnoreCase)).Select(x => x.StandId).FirstOrDefault(); }
        public IList<string> BridgeIds() { return _configurations.GetConfigurations().Select(x => x.BridgeId).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList(); }
        public void NoteRemoteStop(string bridgeId, string method, string reason, DateTime utcNow)
        {
            if (_runtimeService != null) _runtimeService.NoteRemoteStop(bridgeId, method, reason, null, utcNow);
        }
        public void UpdateStatus(BridgeSession session, BridgeStatus status)
        {
            if (status == null) return;
            status.BridgeId = session.BridgeId;
            session.SetLastStatus(status);
            if (_runtimeService != null)
            {
                try { _runtimeService.Observe(status); }
                catch (Exception ex) { Console.WriteLine("{0:O} 登机桥 {1} 运行时长记录失败: {2}", DateTime.UtcNow, session.BridgeId, ex.Message); }
            }
        }

        public IList<BridgeStatus> Statuses()
        {
            var result = new List<BridgeStatus>();
            foreach (var configuration in _configurations.GetConfigurations())
            {
                BridgeSession session;
                _sessions.TryGetValue(configuration.BridgeId, out session);
                var source = session == null ? null : session.LastStatus;
                result.Add(new BridgeStatus
                {
                    BridgeId = configuration.BridgeId, StandId = configuration.StandId, ConfiguredIp = configuration.IpAddress,
                    TransportMethod = configuration.TransportMethod, Online = session != null,
                    IoConnected = source != null && source.IoConnected, BridgeRunning = source != null && source.BridgeRunning,
                    Do1RemoteStart = source != null && source.Do1RemoteStart, Do2CutOriginal = source != null && source.Do2CutOriginal,
                    Mode = source == null ? ControlMode.Release : source.Mode,
                    UpdatedUtc = source == null ? DateTime.UtcNow : source.UpdatedUtc,
                    LeaseExpiresUtc = source == null ? null : source.LeaseExpiresUtc,
                    Error = session == null ? "工控机离线" : source == null ? "等待首个状态上报" : source.Error
                });
            }
            return result.OrderBy(x => x.BridgeId).ToList();
        }
    }

    public sealed class BridgeSession
    {
        private readonly TcpClient _client;
        private readonly SecureFrameChannel _channel;
        private readonly ConcurrentDictionary<string, TaskCompletionSource<CommandResult>> _pending = new ConcurrentDictionary<string, TaskCompletionSource<CommandResult>>();
        public string BridgeId { get; private set; }
        public string RemoteIpAddress { get; private set; }
        public BridgeStatus LastStatus { get; private set; }
        internal void SetLastStatus(BridgeStatus status) { LastStatus = status; }

        public BridgeSession(TcpClient client, SecureFrameChannel channel, string bridgeId, string remoteIpAddress)
        {
            _client = client; _channel = channel; BridgeId = bridgeId; RemoteIpAddress = remoteIpAddress;
        }

        public void Run(BridgeRegistry registry)
        {
            try
            {
                while (true)
                {
                    var envelope = _channel.ReadEnvelope();
                    if (envelope.Type == MessageTypes.Status) registry.UpdateStatus(this, SecureFrameChannel.Payload<BridgeStatus>(envelope));
                    else if (envelope.Type == MessageTypes.CommandResult)
                    {
                        var result = SecureFrameChannel.Payload<CommandResult>(envelope);
                        registry.UpdateStatus(this, result.Status);
                        TaskCompletionSource<CommandResult> waiter;
                        if (_pending.TryRemove(result.RequestId, out waiter)) waiter.TrySetResult(result);
                    }
                }
            }
            finally { registry.Remove(this); Close(); }
        }

        public CommandResult Send(ControlMode mode, int leaseSeconds, int timeoutMilliseconds)
        {
            var request = new CommandMessage { RequestId = Guid.NewGuid().ToString("N"), Mode = mode, LeaseSeconds = leaseSeconds };
            var waiter = new TaskCompletionSource<CommandResult>();
            if (!_pending.TryAdd(request.RequestId, waiter)) throw new InvalidOperationException("Duplicate request ID.");
            try
            {
                _channel.Write(MessageTypes.Command, request);
                if (!waiter.Task.Wait(timeoutMilliseconds)) throw new TimeoutException("工控机命令响应超时。执行结果未知，请检查状态后再操作。 ");
                return waiter.Task.Result;
            }
            finally { TaskCompletionSource<CommandResult> ignored; _pending.TryRemove(request.RequestId, out ignored); }
        }
        public void Close() { try { _client.Close(); } catch { } }
    }
}
