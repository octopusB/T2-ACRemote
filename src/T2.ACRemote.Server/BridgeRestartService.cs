using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using System.Threading;
using MongoDB.Bson;
using MongoDB.Driver;
using T2.ACRemote.Common;

namespace T2.ACRemote.Server
{
    [DataContract]
    public sealed class BridgeRestartRecord
    {
        [DataMember(Order = 1)] public string Id { get; set; }
        [DataMember(Order = 2)] public string BridgeId { get; set; }
        [DataMember(Order = 3)] public string StandId { get; set; }
        [DataMember(Order = 4)] public DateTime StartedUtc { get; set; }
        [DataMember(Order = 5)] public DateTime? CompletedUtc { get; set; }
        [DataMember(Order = 6)] public double? DurationSeconds { get; set; }
        [DataMember(Order = 7)] public bool? Success { get; set; }
        [DataMember(Order = 8)] public string Method { get; set; }
        [DataMember(Order = 9)] public string Status { get; set; }
        [DataMember(Order = 10)] public string Message { get; set; }
        [DataMember(Order = 11)] public int TimeoutSeconds { get; set; }
    }

    [DataContract]
    public sealed class BridgeRestartSnapshot
    {
        [DataMember(Order = 1)] public bool AutomaticEnabled { get; set; }
        [DataMember(Order = 2)] public int IntervalHours { get; set; }
        [DataMember(Order = 3)] public int TimeoutSeconds { get; set; }
        [DataMember(Order = 4)] public IList<BridgeRestartRecord> LatestRecords { get; set; }
    }

    public interface IBridgeRestartStore
    {
        bool GetAutomaticEnabled();
        void SetAutomaticEnabled(bool enabled);
        IList<BridgeRestartRecord> GetLatestRecords();
        void Save(BridgeRestartRecord record);
    }

    public sealed class MongoBridgeRestartStore : IBridgeRestartStore
    {
        private const string SettingsId = "automatic-restart-settings";
        private readonly IMongoCollection<BsonDocument> _collection;

        public MongoBridgeRestartStore(IMongoDatabase database, string collectionName)
        {
            _collection = database.GetCollection<BsonDocument>(collectionName);
        }

        public bool GetAutomaticEnabled()
        {
            var document = _collection.Find(Builders<BsonDocument>.Filter.Eq("_id", SettingsId)).FirstOrDefault();
            BsonValue value;
            return document != null && document.TryGetValue("automaticEnabled", out value) && value.IsBoolean && value.AsBoolean;
        }

        public void SetAutomaticEnabled(bool enabled)
        {
            var document = new BsonDocument
            {
                { "_id", SettingsId }, { "type", "settings" }, { "automaticEnabled", enabled }, { "updatedUtc", DateTime.UtcNow }
            };
            _collection.ReplaceOne(Builders<BsonDocument>.Filter.Eq("_id", SettingsId), document, new ReplaceOptions { IsUpsert = true });
        }

        public IList<BridgeRestartRecord> GetLatestRecords()
        {
            var documents = _collection.Find(Builders<BsonDocument>.Filter.Eq("type", "restart"))
                .Sort(Builders<BsonDocument>.Sort.Descending("startedUtc")).Limit(5000).ToList();
            return documents.Select(Map).Where(x => x != null)
                .GroupBy(x => x.BridgeId, StringComparer.OrdinalIgnoreCase).Select(x => x.First()).ToList();
        }

        public void Save(BridgeRestartRecord record)
        {
            if (string.IsNullOrWhiteSpace(record.Id)) record.Id = ObjectId.GenerateNewId().ToString();
            var document = new BsonDocument
            {
                { "_id", ObjectId.Parse(record.Id) }, { "type", "restart" },
                { "bridge", record.BridgeId ?? string.Empty }, { "stand", record.StandId ?? string.Empty },
                { "startedUtc", record.StartedUtc }, { "completedUtc", record.CompletedUtc.HasValue ? (BsonValue)record.CompletedUtc.Value : BsonNull.Value },
                { "durationSeconds", record.DurationSeconds.HasValue ? (BsonValue)record.DurationSeconds.Value : BsonNull.Value },
                { "success", record.Success.HasValue ? (BsonValue)record.Success.Value : BsonNull.Value },
                { "method", record.Method ?? string.Empty }, { "status", record.Status ?? string.Empty },
                { "message", record.Message ?? string.Empty }, { "timeoutSeconds", record.TimeoutSeconds },
                { "updatedUtc", DateTime.UtcNow }
            };
            _collection.ReplaceOne(Builders<BsonDocument>.Filter.Eq("_id", ObjectId.Parse(record.Id)), document, new ReplaceOptions { IsUpsert = true });
        }

        private static BridgeRestartRecord Map(BsonDocument document)
        {
            BsonValue started;
            if (!document.TryGetValue("startedUtc", out started) || !started.IsBsonDateTime) return null;
            return new BridgeRestartRecord
            {
                Id = document["_id"].ToString(), BridgeId = Text(document, "bridge"), StandId = Text(document, "stand"),
                StartedUtc = started.AsBsonDateTime.ToUniversalTime(), CompletedUtc = Date(document, "completedUtc"),
                DurationSeconds = Number(document, "durationSeconds"), Success = Boolean(document, "success"),
                Method = Text(document, "method"), Status = Text(document, "status"), Message = Text(document, "message"),
                TimeoutSeconds = (int)(Number(document, "timeoutSeconds") ?? 0)
            };
        }

        private static string Text(BsonDocument d, string name) { BsonValue v; return d.TryGetValue(name, out v) && !v.IsBsonNull ? v.ToString() : null; }
        private static DateTime? Date(BsonDocument d, string name) { BsonValue v; return d.TryGetValue(name, out v) && v.IsBsonDateTime ? v.AsBsonDateTime.ToUniversalTime() : (DateTime?)null; }
        private static double? Number(BsonDocument d, string name) { BsonValue v; return d.TryGetValue(name, out v) && v.IsNumeric ? v.ToDouble() : (double?)null; }
        private static bool? Boolean(BsonDocument d, string name) { BsonValue v; return d.TryGetValue(name, out v) && v.IsBoolean ? v.AsBoolean : (bool?)null; }
    }

    public sealed class BridgeRestartService
    {
        private readonly BridgeRegistry _registry;
        private readonly FlightLinkageService _flights;
        private readonly IBridgeRestartStore _store;
        private readonly ConcurrentDictionary<string, BridgeRestartRecord> _latest = new ConcurrentDictionary<string, BridgeRestartRecord>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, BridgeRestartRecord> _active = new ConcurrentDictionary<string, BridgeRestartRecord>(StringComparer.OrdinalIgnoreCase);
        private readonly int _intervalHours;
        private readonly int _timeoutSeconds;
        private volatile bool _automaticEnabled;
        private volatile bool _stopping;
        private Thread _thread;

        public BridgeRestartService(BridgeRegistry registry, FlightLinkageService flights, IBridgeRestartStore store, int intervalHours, int timeoutSeconds)
        {
            _registry = registry; _flights = flights; _store = store;
            _intervalHours = Math.Max(1, intervalHours); _timeoutSeconds = Math.Max(30, timeoutSeconds);
            _automaticEnabled = store.GetAutomaticEnabled();
            foreach (var record in store.GetLatestRecords())
            {
                if (string.Equals(record.Status, "restarting", StringComparison.OrdinalIgnoreCase))
                {
                    var now = DateTime.UtcNow;
                    record.CompletedUtc = now; record.DurationSeconds = Math.Max(0, (now - record.StartedUtc).TotalSeconds);
                    record.Success = false; record.Status = "failed"; record.Message = "Server 重启导致上一次 IO 重启跟踪中断，请检查现场状态。";
                    store.Save(record);
                }
                _latest[record.BridgeId] = record;
            }
        }

        public void Start() { _thread = new Thread(Run) { IsBackground = true, Name = "BridgeRestart" }; _thread.Start(); }
        public void Stop() { _stopping = true; if (_thread != null) _thread.Join(3000); }

        public BridgeRestartSnapshot Snapshot()
        {
            return new BridgeRestartSnapshot
            {
                AutomaticEnabled = _automaticEnabled, IntervalHours = _intervalHours, TimeoutSeconds = _timeoutSeconds,
                LatestRecords = _latest.Values.OrderBy(x => x.BridgeId).Select(Clone).ToList()
            };
        }

        public void SetAutomaticEnabled(bool enabled)
        {
            _store.SetAutomaticEnabled(enabled); _automaticEnabled = enabled;
        }

        public BridgeRestartRecord RestartManual(string bridgeId)
        {
            return StartRestart(bridgeId, "manual_remote", DateTime.UtcNow);
        }

        public void Enrich(IList<BridgeStatus> statuses)
        {
            foreach (var status in statuses)
            {
                BridgeRestartRecord record;
                _latest.TryGetValue(status.BridgeId, out record);
                status.AutomaticRestartEnabled = _automaticEnabled;
                status.LastRestartUtc = record == null ? (DateTime?)null : record.StartedUtc;
                status.RestartStatus = record == null ? "never" : record.Status;
                status.RestartMessage = record == null ? "暂无重启记录" : record.Message;
            }
        }

        private void Run()
        {
            while (!_stopping)
            {
                try { Tick(DateTime.UtcNow); }
                catch (Exception ex) { Console.WriteLine("{0:O} IO 自动重启调度异常: {1}", DateTime.UtcNow, ex.Message); }
                for (var i = 0; i < 10 && !_stopping; i++) Thread.Sleep(500);
            }
        }

        internal void Tick(DateTime now)
        {
            foreach (var pair in _active.ToArray())
            {
                var record = pair.Value;
                var session = _registry.Get(record.BridgeId);
                if ((now - record.StartedUtc).TotalSeconds >= _timeoutSeconds) Complete(record, false, "timeout", "IO 控制器重启超时，请现场检查。", now);
                else if ((now - record.StartedUtc).TotalSeconds >= 10 && session != null && session.LastStatus != null && session.LastStatus.IoConnected && session.LastStatus.UpdatedUtc > record.StartedUtc)
                    Complete(record, true, "success", "IO 控制器已恢复通信。", now);
            }
            if (!_automaticEnabled) return;
            foreach (var bridgeId in _registry.BridgeIds())
            {
                if (_active.ContainsKey(bridgeId)) continue;
                BridgeRestartRecord latest;
                _latest.TryGetValue(bridgeId, out latest);
                if (!IsDue(latest == null ? (DateTime?)null : latest.StartedUtc, now, _intervalHours)) continue;
                string reason;
                if (!_flights.CanRestartBridge(bridgeId, now, out reason)) continue;
                try { StartRestart(bridgeId, "automatic_remote", now); }
                catch (Exception ex) { Console.WriteLine("{0:O} 桥 {1} 自动重启未执行: {2}", now, bridgeId, ex.Message); }
            }
        }

        public static bool IsDue(DateTime? lastRestartUtc, DateTime utcNow, int intervalHours)
        {
            return !lastRestartUtc.HasValue || utcNow >= lastRestartUtc.Value.AddHours(Math.Max(1, intervalHours));
        }

        private BridgeRestartRecord StartRestart(string bridgeId, string method, DateTime now)
        {
            if (!_registry.BridgeIds().Contains(bridgeId, StringComparer.OrdinalIgnoreCase)) throw new InvalidOperationException("数据库中没有该桥配置。");
            string safetyReason;
            if (!_flights.CanRestartBridge(bridgeId, now, out safetyReason)) throw new InvalidOperationException(safetyReason);
            var session = _registry.Get(bridgeId);
            if (session == null || session.LastStatus == null || !session.LastStatus.IoConnected) throw new InvalidOperationException("工控机或 IO 控制器不在线，无法软件重启。");
            if (_active.ContainsKey(bridgeId)) throw new InvalidOperationException("该桥 IO 控制器正在重启中。");
            var record = new BridgeRestartRecord
            {
                Id = ObjectId.GenerateNewId().ToString(), BridgeId = bridgeId, StandId = _registry.GetStandId(bridgeId), StartedUtc = now,
                Method = method, Status = "restarting", Message = "重启命令正在执行，等待 IO 控制器恢复通信。", TimeoutSeconds = _timeoutSeconds
            };
            if (!_active.TryAdd(bridgeId, record)) throw new InvalidOperationException("该桥 IO 控制器正在重启中。");
            try { _store.Save(record); }
            catch { BridgeRestartRecord ignored; _active.TryRemove(bridgeId, out ignored); throw; }
            _latest[bridgeId] = record;
            try
            {
                var result = session.Send(ControlMode.RestartIo, 10, 8000);
                if (!result.Success)
                {
                    Complete(record, false, "failed", result.Message, DateTime.UtcNow);
                    throw new InvalidOperationException(result.Message);
                }
            }
            catch (TimeoutException)
            {
                record.Message = "重启命令已发送，工控机响应中断，继续等待 IO 恢复。"; _store.Save(record);
            }
            catch (InvalidOperationException) { throw; }
            catch (Exception ex)
            {
                Complete(record, false, "failed", ex.Message, DateTime.UtcNow);
                throw new InvalidOperationException("重启命令执行失败: " + ex.Message, ex);
            }
            return Clone(record);
        }

        private void Complete(BridgeRestartRecord record, bool success, string status, string message, DateTime now)
        {
            BridgeRestartRecord ignored;
            if (!_active.TryRemove(record.BridgeId, out ignored)) return;
            record.CompletedUtc = now; record.DurationSeconds = Math.Max(0, (now - record.StartedUtc).TotalSeconds);
            record.Success = success; record.Status = status; record.Message = message;
            _latest[record.BridgeId] = record; _store.Save(record);
        }

        private static BridgeRestartRecord Clone(BridgeRestartRecord x)
        {
            return new BridgeRestartRecord { Id = x.Id, BridgeId = x.BridgeId, StandId = x.StandId, StartedUtc = x.StartedUtc, CompletedUtc = x.CompletedUtc, DurationSeconds = x.DurationSeconds, Success = x.Success, Method = x.Method, Status = x.Status, Message = x.Message, TimeoutSeconds = x.TimeoutSeconds };
        }
    }
}
