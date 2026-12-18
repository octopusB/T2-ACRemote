using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using MongoDB.Bson;
using MongoDB.Driver;
using T2.ACRemote.Common;

namespace T2.ACRemote.Server
{
    public sealed class BridgeRuntimeRecord
    {
        public string Id { get; set; }
        public string BridgeId { get; set; }
        public string StandId { get; set; }
        public DateTime StartUtc { get; set; }
        public DateTime? EndUtc { get; set; }
        public long? DurationSeconds { get; set; }
        public string Status { get; set; }
        public bool Abnormal { get; set; }
        public string AbnormalReason { get; set; }
        public long SavedDurationSeconds { get; set; }
        public int SavingCount { get; set; }
        public DateTime? SavingStartedUtc { get; set; }
        public string SavingMethod { get; set; }
        public string SavingReason { get; set; }
    }

    public sealed class BridgeRuntimeMonthlyRecord
    {
        public string BridgeId { get; set; }
        public string StandId { get; set; }
        public int Year { get; set; }
        public int Month { get; set; }
        public long DurationSeconds { get; set; }
        public int RunCount { get; set; }
        public long SavedDurationSeconds { get; set; }
        public int SavingCount { get; set; }
    }

    [DataContract]
    public sealed class BridgeRuntimeStatistics
    {
        [DataMember(Order = 1)] public string BridgeId { get; set; }
        [DataMember(Order = 2)] public string StandId { get; set; }
        [DataMember(Order = 3)] public long MonthDurationSeconds { get; set; }
        [DataMember(Order = 4)] public int MonthRunCount { get; set; }
        [DataMember(Order = 5)] public long YearDurationSeconds { get; set; }
        [DataMember(Order = 6)] public int YearRunCount { get; set; }
        [DataMember(Order = 7)] public bool IsRunning { get; set; }
        [DataMember(Order = 8)] public DateTime? CurrentRunStartedUtc { get; set; }
        [DataMember(Order = 9)] public long CurrentRunDurationSeconds { get; set; }
        [DataMember(Order = 10)] public DateTime UpdatedUtc { get; set; }
        [DataMember(Order = 11)] public long MonthSavedDurationSeconds { get; set; }
        [DataMember(Order = 12)] public int MonthSavingCount { get; set; }
        [DataMember(Order = 13)] public long YearSavedDurationSeconds { get; set; }
        [DataMember(Order = 14)] public int YearSavingCount { get; set; }
        [DataMember(Order = 15)] public bool IsSaving { get; set; }
        [DataMember(Order = 16)] public DateTime? CurrentSavingStartedUtc { get; set; }
        [DataMember(Order = 17)] public long CurrentSavingDurationSeconds { get; set; }
    }

    public interface IBridgeRuntimeStore
    {
        BridgeRuntimeRecord GetOpen(string bridgeId);
        BridgeRuntimeRecord Start(string bridgeId, string standId, DateTime startUtc);
        void Complete(BridgeRuntimeRecord record, DateTime endUtc, bool abnormal, string abnormalReason);
        void AddMonthly(string bridgeId, string standId, int year, int month, long durationSeconds, int runCount, DateTime firstUtc, DateTime lastUtc);
        void StartSaving(BridgeRuntimeRecord record, DateTime startUtc, string method, string reason, string commandId);
        void CompleteSaving(BridgeRuntimeRecord record, DateTime endUtc, string endSource, bool abnormal, string abnormalReason);
        void AddMonthlySaving(string bridgeId, string standId, int year, int month, long durationSeconds, int savingCount, DateTime firstUtc, DateTime lastUtc);
        IList<BridgeRuntimeMonthlyRecord> GetMonthly(int year);
    }

    public sealed class MongoBridgeRuntimeStore : IBridgeRuntimeStore
    {
        private readonly IMongoCollection<BsonDocument> _runtime;
        private readonly IMongoCollection<BsonDocument> _monthly;

        public MongoBridgeRuntimeStore(IMongoDatabase database, string runtimeCollection, string monthlyCollection)
        {
            _runtime = database.GetCollection<BsonDocument>(runtimeCollection);
            _monthly = database.GetCollection<BsonDocument>(monthlyCollection);
        }

        public BridgeRuntimeRecord GetOpen(string bridgeId)
        {
            var filter = Builders<BsonDocument>.Filter.Eq("bridge", bridgeId) & Builders<BsonDocument>.Filter.Eq("status", "running");
            var document = _runtime.Find(filter).Sort(Builders<BsonDocument>.Sort.Descending("startTime")).FirstOrDefault();
            return document == null ? null : Map(document);
        }

        public BridgeRuntimeRecord Start(string bridgeId, string standId, DateTime startUtc)
        {
            var record = new BridgeRuntimeRecord
            {
                Id = ObjectId.GenerateNewId().ToString(), BridgeId = bridgeId, StandId = standId,
                StartUtc = startUtc, Status = "running"
            };
            _runtime.InsertOne(new BsonDocument
            {
                { "_id", ObjectId.Parse(record.Id) }, { "bridge", bridgeId }, { "stand", standId ?? string.Empty },
                { "startTime", startUtc }, { "endTime", BsonNull.Value }, { "durationSeconds", BsonNull.Value },
                { "status", "running" }, { "startSource", "DI1" }, { "endSource", BsonNull.Value },
                { "startValue", true }, { "endValue", BsonNull.Value }, { "createdAt", DateTime.UtcNow },
                { "updatedAt", DateTime.UtcNow }, { "abnormal", false }, { "abnormalReason", BsonNull.Value },
                { "savedDurationSeconds", 0L }, { "savingCount", 0 }, { "savingSegments", new BsonArray() }
            });
            return record;
        }

        public void Complete(BridgeRuntimeRecord record, DateTime endUtc, bool abnormal, string abnormalReason)
        {
            if (endUtc < record.StartUtc) endUtc = record.StartUtc;
            var seconds = Math.Max(0L, (long)(endUtc - record.StartUtc).TotalSeconds);
            var id = ObjectId.Parse(record.Id);
            var filter = Builders<BsonDocument>.Filter.Eq("_id", id) & Builders<BsonDocument>.Filter.Eq("status", "running");
            var update = Builders<BsonDocument>.Update
                .Set("endTime", endUtc).Set("durationSeconds", seconds).Set("status", abnormal ? "abnormal" : "completed")
                .Set("endSource", "DI1").Set("endValue", false).Set("updatedAt", DateTime.UtcNow)
                .Set("abnormal", abnormal).Set("abnormalReason", abnormal ? (abnormalReason ?? string.Empty) : null);
            var result = _runtime.UpdateOne(filter, update);
            if (result.ModifiedCount != 1) throw new InvalidOperationException("运行记录已被其他进程结束，未重复统计。");
            record.EndUtc = endUtc; record.DurationSeconds = seconds; record.Status = abnormal ? "abnormal" : "completed";
            record.Abnormal = abnormal; record.AbnormalReason = abnormalReason;
        }

        public void AddMonthly(string bridgeId, string standId, int year, int month, long durationSeconds, int runCount, DateTime firstUtc, DateTime lastUtc)
        {
            var id = bridgeId + "-" + year.ToString("0000") + "-" + month.ToString("00");
            var filter = Builders<BsonDocument>.Filter.Eq("_id", id);
            var update = Builders<BsonDocument>.Update
                .SetOnInsert("bridge", bridgeId).SetOnInsert("stand", standId ?? string.Empty)
                .SetOnInsert("year", year).SetOnInsert("month", month)
                .Inc("durationSeconds", durationSeconds).Inc("runCount", runCount)
                .Min("firstRunTime", firstUtc).Max("lastRunTime", lastUtc).Set("updatedAt", DateTime.UtcNow);
            _monthly.UpdateOne(filter, update, new UpdateOptions { IsUpsert = true });
        }

        public void StartSaving(BridgeRuntimeRecord record, DateTime startUtc, string method, string reason, string commandId)
        {
            var filter = Builders<BsonDocument>.Filter.Eq("_id", ObjectId.Parse(record.Id)) &
                         Builders<BsonDocument>.Filter.Eq("status", "running") &
                         Builders<BsonDocument>.Filter.Ne("savingSegments.status", "saving");
            var segment = new BsonDocument
            {
                { "startTime", startUtc }, { "endTime", BsonNull.Value }, { "durationSeconds", BsonNull.Value },
                { "status", "saving" }, { "method", method ?? "unknown" }, { "reason", reason ?? string.Empty },
                { "startCommandId", string.IsNullOrWhiteSpace(commandId) ? (BsonValue)BsonNull.Value : commandId },
                { "startSource", "DO2" }, { "endSource", BsonNull.Value }, { "abnormal", false }, { "abnormalReason", BsonNull.Value }
            };
            var update = Builders<BsonDocument>.Update.Push("savingSegments", segment).Inc("savingCount", 1).Set("updatedAt", DateTime.UtcNow);
            var result = _runtime.UpdateOne(filter, update);
            if (result.ModifiedCount != 1) return;
            record.SavingStartedUtc = startUtc; record.SavingMethod = method; record.SavingReason = reason; record.SavingCount++;
        }

        public void CompleteSaving(BridgeRuntimeRecord record, DateTime endUtc, string endSource, bool abnormal, string abnormalReason)
        {
            if (!record.SavingStartedUtc.HasValue) return;
            if (endUtc < record.SavingStartedUtc.Value) endUtc = record.SavingStartedUtc.Value;
            var seconds = Math.Max(0L, (long)(endUtc - record.SavingStartedUtc.Value).TotalSeconds);
            var filter = Builders<BsonDocument>.Filter.Eq("_id", ObjectId.Parse(record.Id)) &
                         Builders<BsonDocument>.Filter.ElemMatch("savingSegments", Builders<BsonDocument>.Filter.Eq("status", "saving"));
            var update = Builders<BsonDocument>.Update
                .Set("savingSegments.$.endTime", endUtc).Set("savingSegments.$.durationSeconds", seconds)
                .Set("savingSegments.$.status", abnormal ? "abnormal" : "completed")
                .Set("savingSegments.$.endSource", endSource ?? string.Empty)
                .Set("savingSegments.$.abnormal", abnormal)
                .Set("savingSegments.$.abnormalReason", abnormal ? (abnormalReason ?? string.Empty) : null)
                .Inc("savedDurationSeconds", seconds).Set("updatedAt", DateTime.UtcNow);
            var result = _runtime.UpdateOne(filter, update);
            if (result.ModifiedCount != 1) throw new InvalidOperationException("节省时长记录已结束，未重复统计。");
            record.SavedDurationSeconds += seconds; record.SavingStartedUtc = null; record.SavingMethod = null; record.SavingReason = null;
        }

        public void AddMonthlySaving(string bridgeId, string standId, int year, int month, long durationSeconds, int savingCount, DateTime firstUtc, DateTime lastUtc)
        {
            var id = bridgeId + "-" + year.ToString("0000") + "-" + month.ToString("00");
            var filter = Builders<BsonDocument>.Filter.Eq("_id", id);
            var update = Builders<BsonDocument>.Update
                .SetOnInsert("bridge", bridgeId).SetOnInsert("stand", standId ?? string.Empty)
                .SetOnInsert("year", year).SetOnInsert("month", month)
                .Inc("savedDurationSeconds", durationSeconds).Inc("savingCount", savingCount)
                .Min("firstSavingTime", firstUtc).Max("lastSavingTime", lastUtc).Set("updatedAt", DateTime.UtcNow);
            _monthly.UpdateOne(filter, update, new UpdateOptions { IsUpsert = true });
        }

        public IList<BridgeRuntimeMonthlyRecord> GetMonthly(int year)
        {
            return _monthly.Find(Builders<BsonDocument>.Filter.Eq("year", year)).ToList().Select(x => new BridgeRuntimeMonthlyRecord
            {
                BridgeId = Text(x, "bridge"), StandId = Text(x, "stand"), Year = Int(x, "year"), Month = Int(x, "month"),
                DurationSeconds = Long(x, "durationSeconds"), RunCount = Int(x, "runCount"),
                SavedDurationSeconds = Long(x, "savedDurationSeconds"), SavingCount = Int(x, "savingCount")
            }).ToList();
        }

        private static BridgeRuntimeRecord Map(BsonDocument x)
        {
            return new BridgeRuntimeRecord
            {
                Id = x["_id"].ToString(), BridgeId = Text(x, "bridge"), StandId = Text(x, "stand"),
                StartUtc = Date(x, "startTime") ?? DateTime.UtcNow, EndUtc = Date(x, "endTime"),
                DurationSeconds = x.Contains("durationSeconds") && x["durationSeconds"].IsNumeric ? (long?)x["durationSeconds"].ToInt64() : null,
                Status = Text(x, "status"), Abnormal = x.Contains("abnormal") && x["abnormal"].IsBoolean && x["abnormal"].AsBoolean,
                AbnormalReason = Text(x, "abnormalReason"), SavedDurationSeconds = Long(x, "savedDurationSeconds"),
                SavingCount = Int(x, "savingCount"), SavingStartedUtc = ActiveSavingDate(x, "startTime"),
                SavingMethod = ActiveSavingText(x, "method"), SavingReason = ActiveSavingText(x, "reason")
            };
        }

        private static BsonDocument ActiveSaving(BsonDocument x)
        {
            BsonValue value;
            if (!x.TryGetValue("savingSegments", out value) || !value.IsBsonArray) return null;
            return value.AsBsonArray.Where(v => v.IsBsonDocument).Select(v => v.AsBsonDocument)
                .LastOrDefault(v => string.Equals(Text(v, "status"), "saving", StringComparison.OrdinalIgnoreCase));
        }
        private static DateTime? ActiveSavingDate(BsonDocument x, string name) { var segment = ActiveSaving(x); return segment == null ? null : Date(segment, name); }
        private static string ActiveSavingText(BsonDocument x, string name) { var segment = ActiveSaving(x); return segment == null ? null : Text(segment, name); }

        private static string Text(BsonDocument x, string name) { BsonValue v; return x.TryGetValue(name, out v) && !v.IsBsonNull ? v.ToString() : null; }
        private static int Int(BsonDocument x, string name) { BsonValue v; return x.TryGetValue(name, out v) && v.IsNumeric ? v.ToInt32() : 0; }
        private static long Long(BsonDocument x, string name) { BsonValue v; return x.TryGetValue(name, out v) && v.IsNumeric ? v.ToInt64() : 0L; }
        private static DateTime? Date(BsonDocument x, string name) { BsonValue v; return x.TryGetValue(name, out v) && v.IsBsonDateTime ? (DateTime?)v.AsBsonDateTime.ToUniversalTime() : null; }
    }

    public sealed class BridgeRuntimeService
    {
        private sealed class State
        {
            public bool Initialized;
            public bool ConfirmedRunning;
            public bool CandidateRunning;
            public DateTime CandidateSinceUtc;
            public BridgeRuntimeRecord OpenRecord;
            public bool LastDo2CutOriginal;
            public string PendingSavingMethod;
            public string PendingSavingReason;
            public string PendingCommandId;
            public DateTime? PendingSavingUtc;
        }

        private readonly object _sync = new object();
        private readonly Dictionary<string, State> _states = new Dictionary<string, State>(StringComparer.OrdinalIgnoreCase);
        private readonly IBridgeRuntimeStore _store;
        private readonly IBridgeConfigurationProvider _configurations;
        private readonly int _debounceSeconds;
        private readonly TimeZoneInfo _chinaTimeZone;

        public BridgeRuntimeService(IBridgeRuntimeStore store, IBridgeConfigurationProvider configurations, int debounceSeconds)
        {
            _store = store; _configurations = configurations; _debounceSeconds = Math.Max(0, debounceSeconds);
            _chinaTimeZone = FindChinaTimeZone();
        }

        public void Observe(BridgeStatus status)
        {
            if (status == null || string.IsNullOrWhiteSpace(status.BridgeId) || !status.IoConnected) return;
            var now = status.UpdatedUtc.Kind == DateTimeKind.Utc ? status.UpdatedUtc : status.UpdatedUtc.ToUniversalTime();
            lock (_sync)
            {
                State state;
                if (!_states.TryGetValue(status.BridgeId, out state))
                {
                    state = Initialize(status, now);
                    _states[status.BridgeId] = state;
                    return;
                }
                state.LastDo2CutOriginal = status.Do2CutOriginal;
                if (status.BridgeRunning == state.ConfirmedRunning)
                {
                    state.CandidateRunning = state.ConfirmedRunning; state.CandidateSinceUtc = now;
                }
                else if (status.BridgeRunning != state.CandidateRunning)
                {
                    state.CandidateRunning = status.BridgeRunning; state.CandidateSinceUtc = now;
                }
                else if ((now - state.CandidateSinceUtc).TotalSeconds >= _debounceSeconds)
                    Confirm(status.BridgeId, state, status.BridgeRunning, state.CandidateSinceUtc, false, null);
                if (status.BridgeRunning) ReconcileSaving(status.BridgeId, state, now);
            }
        }

        public void NoteRemoteStop(string bridgeId, string method, string reason, string commandId, DateTime utcNow)
        {
            lock (_sync)
            {
                State state;
                if (!_states.TryGetValue(bridgeId, out state)) return;
                state.PendingSavingMethod = method; state.PendingSavingReason = reason;
                state.PendingCommandId = commandId; state.PendingSavingUtc = utcNow;
            }
        }

        public IList<BridgeRuntimeStatistics> Statistics(DateTime utcNow)
        {
            var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc), _chinaTimeZone);
            var monthly = _store.GetMonthly(local.Year);
            var configurations = _configurations.GetConfigurations();
            lock (_sync)
            {
                return configurations.Select(configuration =>
                {
                    var rows = monthly.Where(x => string.Equals(x.BridgeId, configuration.BridgeId, StringComparison.OrdinalIgnoreCase)).ToList();
                    State state; _states.TryGetValue(configuration.BridgeId, out state);
                    var open = state == null ? _store.GetOpen(configuration.BridgeId) : state.OpenRecord;
                    var currentSeconds = open == null ? 0L : Math.Max(0L, (long)(utcNow - open.StartUtc).TotalSeconds);
                    var currentMonthSeconds = open == null ? 0L : OverlapSeconds(open.StartUtc, utcNow, local.Year, local.Month, _chinaTimeZone);
                    var currentYearSeconds = open == null ? 0L : OverlapSeconds(open.StartUtc, utcNow, local.Year, null, _chinaTimeZone);
                    var savingSeconds = open == null || !open.SavingStartedUtc.HasValue ? 0L : Math.Max(0L, (long)(utcNow - open.SavingStartedUtc.Value).TotalSeconds);
                    var savingMonthSeconds = open == null || !open.SavingStartedUtc.HasValue ? 0L : OverlapSeconds(open.SavingStartedUtc.Value, utcNow, local.Year, local.Month, _chinaTimeZone);
                    var savingYearSeconds = open == null || !open.SavingStartedUtc.HasValue ? 0L : OverlapSeconds(open.SavingStartedUtc.Value, utcNow, local.Year, null, _chinaTimeZone);
                    return new BridgeRuntimeStatistics
                    {
                        BridgeId = configuration.BridgeId, StandId = configuration.StandId,
                        MonthDurationSeconds = rows.Where(x => x.Month == local.Month).Sum(x => x.DurationSeconds) + currentMonthSeconds,
                        MonthRunCount = rows.Where(x => x.Month == local.Month).Sum(x => x.RunCount) + (open != null && IsInLocalMonth(open.StartUtc, local.Year, local.Month, _chinaTimeZone) ? 1 : 0),
                        YearDurationSeconds = rows.Sum(x => x.DurationSeconds) + currentYearSeconds,
                        YearRunCount = rows.Sum(x => x.RunCount) + (open != null && IsInLocalYear(open.StartUtc, local.Year, _chinaTimeZone) ? 1 : 0),
                        IsRunning = open != null, CurrentRunStartedUtc = open == null ? (DateTime?)null : open.StartUtc,
                        CurrentRunDurationSeconds = currentSeconds, UpdatedUtc = utcNow,
                        MonthSavedDurationSeconds = rows.Where(x => x.Month == local.Month).Sum(x => x.SavedDurationSeconds) + savingMonthSeconds,
                        MonthSavingCount = rows.Where(x => x.Month == local.Month).Sum(x => x.SavingCount) + (open != null && open.SavingStartedUtc.HasValue && IsInLocalMonth(open.SavingStartedUtc.Value, local.Year, local.Month, _chinaTimeZone) ? 1 : 0),
                        YearSavedDurationSeconds = rows.Sum(x => x.SavedDurationSeconds) + savingYearSeconds,
                        YearSavingCount = rows.Sum(x => x.SavingCount) + (open != null && open.SavingStartedUtc.HasValue && IsInLocalYear(open.SavingStartedUtc.Value, local.Year, _chinaTimeZone) ? 1 : 0),
                        IsSaving = open != null && open.SavingStartedUtc.HasValue, CurrentSavingStartedUtc = open == null ? null : open.SavingStartedUtc,
                        CurrentSavingDurationSeconds = savingSeconds
                    };
                }).OrderBy(x => x.BridgeId).ToList();
            }
        }

        private State Initialize(BridgeStatus status, DateTime observedUtc)
        {
            var open = _store.GetOpen(status.BridgeId);
            var state = new State { Initialized = true, CandidateRunning = status.BridgeRunning, CandidateSinceUtc = observedUtc, OpenRecord = open, ConfirmedRunning = open != null, LastDo2CutOriginal = status.Do2CutOriginal };
            if (open != null && !status.BridgeRunning)
                Confirm(status.BridgeId, state, false, observedUtc, true, "Server或Bridge恢复后首次有效DI1状态为停止，结束此前未关闭的运行记录。");
            else if (open == null && !status.BridgeRunning)
                state.ConfirmedRunning = false;
            else if (open != null)
                ReconcileSaving(status.BridgeId, state, observedUtc);
            return state;
        }

        private void Confirm(string bridgeId, State state, bool running, DateTime transitionUtc, bool abnormal, string reason)
        {
            var standId = _configurations.GetConfigurations().Where(x => string.Equals(x.BridgeId, bridgeId, StringComparison.OrdinalIgnoreCase)).Select(x => x.StandId).FirstOrDefault();
            if (running)
            {
                if (state.OpenRecord == null) state.OpenRecord = _store.Start(bridgeId, standId, transitionUtc);
            }
            else if (state.OpenRecord != null)
            {
                var record = state.OpenRecord;
                if (record.SavingStartedUtc.HasValue) CompleteSaving(bridgeId, record, transitionUtc, "DI1", abnormal, reason);
                _store.Complete(record, transitionUtc, abnormal, reason);
                var segments = SplitByLocalMonth(record.StartUtc, transitionUtc, _chinaTimeZone);
                for (var i = 0; i < segments.Count; i++)
                {
                    var segment = segments[i];
                    _store.AddMonthly(bridgeId, standId, segment.Year, segment.Month, segment.DurationSeconds,
                        i == 0 ? 1 : 0, segment.StartUtc, segment.EndUtc);
                }
                state.OpenRecord = null;
            }
            state.ConfirmedRunning = running; state.CandidateRunning = running; state.CandidateSinceUtc = transitionUtc;
        }

        private void ReconcileSaving(string bridgeId, State state, DateTime utcNow)
        {
            if (!state.ConfirmedRunning || state.OpenRecord == null) return;
            if (state.LastDo2CutOriginal && !state.OpenRecord.SavingStartedUtc.HasValue)
            {
                var attributed = state.PendingSavingUtc.HasValue && (utcNow - state.PendingSavingUtc.Value).TotalSeconds <= 15;
                _store.StartSaving(state.OpenRecord, utcNow,
                    attributed ? state.PendingSavingMethod : "recovered",
                    attributed ? state.PendingSavingReason : "检测到登机桥运行期间DO2已切断空调原启动回路。",
                    attributed ? state.PendingCommandId : null);
                state.PendingSavingMethod = null; state.PendingSavingReason = null; state.PendingCommandId = null; state.PendingSavingUtc = null;
            }
            else if (!state.LastDo2CutOriginal && state.OpenRecord.SavingStartedUtc.HasValue)
                CompleteSaving(bridgeId, state.OpenRecord, utcNow, "DO2_RELEASED", false, null);
        }

        private void CompleteSaving(string bridgeId, BridgeRuntimeRecord record, DateTime endUtc, string endSource, bool abnormal, string reason)
        {
            if (!record.SavingStartedUtc.HasValue) return;
            var startUtc = record.SavingStartedUtc.Value;
            _store.CompleteSaving(record, endUtc, endSource, abnormal, reason);
            var segments = SplitByLocalMonth(startUtc, endUtc, _chinaTimeZone);
            for (var i = 0; i < segments.Count; i++)
            {
                var segment = segments[i];
                _store.AddMonthlySaving(bridgeId, record.StandId, segment.Year, segment.Month, segment.DurationSeconds,
                    i == 0 ? 1 : 0, segment.StartUtc, segment.EndUtc);
            }
        }

        public sealed class MonthlySegment
        {
            public int Year { get; set; }
            public int Month { get; set; }
            public DateTime StartUtc { get; set; }
            public DateTime EndUtc { get; set; }
            public long DurationSeconds { get; set; }
        }

        public static IList<MonthlySegment> SplitByLocalMonth(DateTime startUtc, DateTime endUtc, TimeZoneInfo timeZone)
        {
            var result = new List<MonthlySegment>();
            if (endUtc < startUtc) endUtc = startUtc;
            var cursor = DateTime.SpecifyKind(startUtc, DateTimeKind.Utc);
            var end = DateTime.SpecifyKind(endUtc, DateTimeKind.Utc);
            while (cursor < end)
            {
                var local = TimeZoneInfo.ConvertTimeFromUtc(cursor, timeZone);
                var nextLocal = new DateTime(local.Year, local.Month, 1).AddMonths(1);
                var nextUtc = TimeZoneInfo.ConvertTimeToUtc(nextLocal, timeZone);
                var segmentEnd = nextUtc < end ? nextUtc : end;
                result.Add(new MonthlySegment { Year = local.Year, Month = local.Month, StartUtc = cursor, EndUtc = segmentEnd, DurationSeconds = Math.Max(0L, (long)(segmentEnd - cursor).TotalSeconds) });
                cursor = segmentEnd;
            }
            return result;
        }

        private static long OverlapSeconds(DateTime startUtc, DateTime endUtc, int year, int? month, TimeZoneInfo timeZone)
        {
            var localStart = month.HasValue ? new DateTime(year, month.Value, 1) : new DateTime(year, 1, 1);
            var localEnd = month.HasValue ? localStart.AddMonths(1) : localStart.AddYears(1);
            var rangeStart = TimeZoneInfo.ConvertTimeToUtc(localStart, timeZone);
            var rangeEnd = TimeZoneInfo.ConvertTimeToUtc(localEnd, timeZone);
            var from = startUtc > rangeStart ? startUtc : rangeStart; var to = endUtc < rangeEnd ? endUtc : rangeEnd;
            return to <= from ? 0L : (long)(to - from).TotalSeconds;
        }

        private static bool IsInLocalMonth(DateTime utc, int year, int month, TimeZoneInfo timeZone) { var x = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), timeZone); return x.Year == year && x.Month == month; }
        private static bool IsInLocalYear(DateTime utc, int year, TimeZoneInfo timeZone) { return TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), timeZone).Year == year; }
        private static TimeZoneInfo FindChinaTimeZone() { try { return TimeZoneInfo.FindSystemTimeZoneById("China Standard Time"); } catch { return TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai"); } }
    }
}
