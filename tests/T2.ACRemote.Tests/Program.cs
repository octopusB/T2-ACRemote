using System;
using System.Collections.Generic;
using T2.ACRemote.Common;
using T2.ACRemote.Server;

namespace T2.ACRemote.Tests
{
    internal static class Program
    {
        private static int _tests;
        private static void Main()
        {
            StartWhenStopped(); RejectStartWhenRunning(); StopWhenRunning(); StopWhenStopped(); ReleaseRestoresLinkage(); BridgeStartReleasesRemoteStart(); BridgeStopReleasesRemoteStop();
            RestartReleasesOutputsBeforeCommand();
            CommandLineSettingsOverrideDefaults(); EnvironmentSettingsOverrideDefaults();
            MultiBridgeStandNormalization(); FlightWindowStartsEarly(); FlightWindowClosesAfterIdle();
            TurnaroundKeepsRunningUntilDeparture(); DepartureWindowStartsEarly(); CompletedTurnaroundClosesAfterIdle();
            RestartRejectedDuringTurnaround(); RestartAllowedAfterDeparture(); RestartRejectedAfterArrivalWithoutDeparture();
            RestartWithoutHistoryIsDue(); RestartBefore24HoursIsNotDue(); RestartAt24HoursIsDue();
            RegisteredConfigurationRoundTrip(); OfflineConfiguredBridgeIsListed();
            RuntimeWithinMonthIsOneSegment(); RuntimeAcrossMonthIsSplitInChinaTime();
            SavingStartsOnDo2AndEndsOnBridgeStop(); SavingEndsWhenDo2IsReleased();
            LinkageSnapshotOmitsDuplicateFlights(); FlightPageRoundTrip();
            Console.WriteLine("PASS: " + _tests + " safety-state tests");
        }
        private static void StartWhenStopped() { var f = new Fake(); var r = Controller(f).Apply(C(ControlMode.RemoteStart)); Yes(r.Success && f.Do1 && !f.Do2, "remote start"); }
        private static void RejectStartWhenRunning() { var f = new Fake { Di1 = true }; var r = Controller(f).Apply(C(ControlMode.RemoteStart)); Yes(!r.Success && !f.Do1 && !f.Do2, "reject remote start while bridge runs"); }
        private static void StopWhenRunning() { var f = new Fake { Di1 = true, Do1 = true }; var r = Controller(f).Apply(C(ControlMode.RemoteStop)); Yes(r.Success && !f.Do1 && f.Do2, "cut original circuit"); }
        private static void StopWhenStopped() { var f = new Fake(); Controller(f).Apply(C(ControlMode.RemoteStop)); Yes(!f.Do1 && !f.Do2, "do not hold cut relay unnecessarily"); }
        private static void ReleaseRestoresLinkage() { var f = new Fake { Do1 = true, Do2 = true }; Controller(f).Apply(C(ControlMode.Release)); Yes(!f.Do1 && !f.Do2, "release linkage"); }
        private static void BridgeStartReleasesRemoteStart() { var f = new Fake(); var c = Controller(f); c.Apply(C(ControlMode.RemoteStart)); f.Di1 = true; c.Poll(); Yes(!f.Do1 && !f.Do2, "bridge start safety release"); }
        private static void BridgeStopReleasesRemoteStop() { var f = new Fake { Di1 = true }; var c = Controller(f); c.Apply(C(ControlMode.RemoteStop)); f.Di1 = false; c.Poll(); Yes(!f.Do1 && !f.Do2, "bridge stop restores original circuit"); }
        private static void RestartReleasesOutputsBeforeCommand() { var f = new Fake { Do1 = true, Do2 = true }; var r = Controller(f).Apply(C(ControlMode.RestartIo)); Yes(r.Success && f.Restarted && !f.Do1 && !f.Do2, "restart releases outputs first"); }
        private static void CommandLineSettingsOverrideDefaults() { var s = new RuntimeSettings(new[] { "--ServerPort=20001" }, new Dictionary<string, string> { { "ServerPort", "19001" } }); Yes(s.GetInt("ServerPort") == 20001, "command-line settings"); }
        private static void EnvironmentSettingsOverrideDefaults() { Environment.SetEnvironmentVariable("T2AC_TESTVALUE", "from-environment"); try { var s = new RuntimeSettings(new string[0], new Dictionary<string, string> { { "TestValue", "default" } }); Yes(s.Get("TestValue") == "from-environment", "environment settings"); } finally { Environment.SetEnvironmentVariable("T2AC_TESTVALUE", null); } }
        private static void MultiBridgeStandNormalization() { Yes(FlightLinkageRules.NormalizeStandId("275A") == "275" && FlightLinkageRules.NormalizeStandId("275B") == "275", "multi-bridge stand normalization"); }
        private static void FlightWindowStartsEarly() { var now = DateTime.UtcNow; Yes(FlightLinkageRules.ShouldRun(now, new[] { now.AddMinutes(10) }, 15, 20), "flight window starts early"); }
        private static void FlightWindowClosesAfterIdle() { var now = DateTime.UtcNow; Yes(!FlightLinkageRules.ShouldRun(now, new[] { now.AddMinutes(-21) }, 15, 20), "flight window closes after idle"); }
        private static void TurnaroundKeepsRunningUntilDeparture()
        {
            var now = DateTime.UtcNow;
            var arrival = Flight("A", now.AddMinutes(-40), "A1", "D1", "B6683");
            var departure = Flight("D", now.AddMinutes(50), "D1", "A1", "B6683");
            Yes(FlightLinkageService.ShouldRun(now, new[] { arrival, departure }, 15, 20), "turnaround remains active until departure");
        }
        private static void DepartureWindowStartsEarly()
        {
            var now = DateTime.UtcNow;
            Yes(FlightLinkageService.ShouldRun(now, new[] { Flight("D", now.AddMinutes(10), "D2", null, "B7788") }, 15, 20), "departure window starts early");
        }
        private static void CompletedTurnaroundClosesAfterIdle()
        {
            var now = DateTime.UtcNow;
            var arrival = Flight("A", now.AddHours(-2), "A3", "D3", "B8899");
            var departure = Flight("D", now.AddMinutes(-21), "D3", "A3", "B8899");
            Yes(!FlightLinkageService.ShouldRun(now, new[] { arrival, departure }, 15, 20), "completed turnaround closes after idle");
        }
        private static void RestartRejectedDuringTurnaround()
        {
            var now = DateTime.UtcNow; string reason;
            var flights = new[] { Flight("A", now.AddMinutes(-40), "A4", "D4", "B9901"), Flight("D", now.AddMinutes(40), "D4", "A4", "B9901") };
            Yes(!FlightLinkageService.CanRestart(now, flights, 15, 20, out reason), "restart rejected while aircraft is at stand");
        }
        private static void RestartAllowedAfterDeparture()
        {
            var now = DateTime.UtcNow; string reason;
            var flights = new[] { Flight("A", now.AddHours(-3), "A5", "D5", "B9902"), Flight("D", now.AddMinutes(-30), "D5", "A5", "B9902") };
            Yes(FlightLinkageService.CanRestart(now, flights, 15, 20, out reason), "restart allowed after departure idle window");
        }
        private static void RestartRejectedAfterArrivalWithoutDeparture()
        {
            var now = DateTime.UtcNow; string reason;
            Yes(!FlightLinkageService.CanRestart(now, new[] { Flight("A", now.AddMinutes(-30), "A6", null, "B9903") }, 15, 20, out reason), "restart rejected after arrival without departure");
        }
        private static void RestartWithoutHistoryIsDue() { Yes(BridgeRestartService.IsDue(null, DateTime.UtcNow, 24), "restart without history is immediately due"); }
        private static void RestartBefore24HoursIsNotDue() { var now = DateTime.UtcNow; Yes(!BridgeRestartService.IsDue(now.AddHours(-23), now, 24), "restart before 24 hours is not due"); }
        private static void RestartAt24HoursIsDue() { var now = DateTime.UtcNow; Yes(BridgeRestartService.IsDue(now.AddHours(-24), now, 24), "restart at 24 hours is due"); }
        private static FlightRecord Flight(string direction, DateTime operationTime, string flid, string afid, string aircraft)
        {
            return new FlightRecord
            {
                Direction = direction, Flid = flid, Afid = afid, AircraftNumber = aircraft,
                EstimatedArrivalUtc = operationTime, EstimatedDepartureUtc = operationTime
            };
        }
        private static void RegisteredConfigurationRoundTrip() { var x = new RegisteredMessage { BridgeId = "277A", StandId = "277", TransportMethod = "serial port", SerialPortName = "COM4" }; var y = Json.Deserialize<RegisteredMessage>(Json.Serialize(x)); Yes(y.BridgeId == "277A" && y.TransportMethod == "serial port" && y.SerialPortName == "COM4", "registered bridge configuration"); }
        private static void OfflineConfiguredBridgeIsListed() { var registry = new BridgeRegistry(new Configs()); var status = registry.Statuses()[0]; Yes(status.BridgeId == "277A" && status.StandId == "277" && !status.Online && status.TransportMethod == "serial port", "offline configured bridge listing"); }
        private static void RuntimeWithinMonthIsOneSegment()
        {
            var zone = ChinaTimeZone();
            var start = new DateTime(2026, 12, 11, 1, 0, 0, DateTimeKind.Utc);
            var segments = BridgeRuntimeService.SplitByLocalMonth(start, start.AddMinutes(95), zone);
            Yes(segments.Count == 1 && segments[0].Year == 2026 && segments[0].Month == 12 && segments[0].DurationSeconds == 5700, "runtime single month segment");
        }
        private static void RuntimeAcrossMonthIsSplitInChinaTime()
        {
            var zone = ChinaTimeZone();
            var start = new DateTime(2026, 12, 31, 15, 50, 0, DateTimeKind.Utc); // 北京时间 23:50
            var end = new DateTime(2026, 12, 31, 16, 20, 0, DateTimeKind.Utc);   // 北京时间次日 00:20
            var segments = BridgeRuntimeService.SplitByLocalMonth(start, end, zone);
            Yes(segments.Count == 2 && segments[0].DurationSeconds == 600 && segments[1].DurationSeconds == 1200 && segments[1].Year == 2027 && segments[1].Month == 1, "runtime split at China month boundary");
        }
        private static TimeZoneInfo ChinaTimeZone() { try { return TimeZoneInfo.FindSystemTimeZoneById("China Standard Time"); } catch { return TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai"); } }
        private static void SavingStartsOnDo2AndEndsOnBridgeStop()
        {
            var store = new RuntimeStore(); var service = new BridgeRuntimeService(store, new Configs(), 0);
            var start = new DateTime(2026, 12, 11, 1, 0, 0, DateTimeKind.Utc);
            service.Observe(RuntimeStatus(true, false, start)); service.Observe(RuntimeStatus(true, false, start.AddSeconds(1)));
            service.NoteRemoteStop("277A", "manual", "test", null, start.AddMinutes(10));
            service.Observe(RuntimeStatus(true, true, start.AddMinutes(10).AddSeconds(1)));
            service.Observe(RuntimeStatus(false, false, start.AddMinutes(40))); service.Observe(RuntimeStatus(false, false, start.AddMinutes(40).AddSeconds(1)));
            Yes(store.Completed && store.SavedSeconds == 1799 && store.SavingMethod == "manual" && store.MonthlySavedSeconds == 1799, "saving ends with bridge stop");
        }
        private static void SavingEndsWhenDo2IsReleased()
        {
            var store = new RuntimeStore(); var service = new BridgeRuntimeService(store, new Configs(), 0);
            var start = new DateTime(2026, 12, 11, 1, 0, 0, DateTimeKind.Utc);
            service.Observe(RuntimeStatus(true, false, start)); service.Observe(RuntimeStatus(true, false, start.AddSeconds(1)));
            service.NoteRemoteStop("277A", "automatic", "test", null, start.AddMinutes(5));
            service.Observe(RuntimeStatus(true, true, start.AddMinutes(5).AddSeconds(1)));
            service.Observe(RuntimeStatus(true, false, start.AddMinutes(20)));
            Yes(!store.Completed && store.SavedSeconds == 899 && store.SavingMethod == "automatic", "saving ends when DO2 is released");
        }
        private static BridgeStatus RuntimeStatus(bool running, bool do2, DateTime utc) { return new BridgeStatus { BridgeId = "277A", IoConnected = true, BridgeRunning = running, Do2CutOriginal = do2, UpdatedUtc = utc }; }
        private static void LinkageSnapshotOmitsDuplicateFlights()
        {
            var state = new BridgeFlightLinkageState { BridgeId = "277A", RelevantFlights = new List<FlightRecord> { Flight("A", DateTime.UtcNow, "F1", null, "B1") } };
            Yes(!Json.Serialize(state).Contains("RelevantFlights"), "linkage API omits duplicated flight details");
        }
        private static void FlightPageRoundTrip()
        {
            var now = DateTime.UtcNow;
            var flight = Flight("D", now, "F2", null, "B2");
            flight.ScheduledArrivalUtc = now; flight.EstimatedArrivalUtc = now;
            flight.ScheduledDepartureUtc = now; flight.EstimatedDepartureUtc = now; flight.UpdatedUtc = now;
            var page = new FlightPage { Total = 51, Page = 2, PageSize = 50, Items = new List<FlightRecord> { flight }, UpdatedUtc = now };
            var copy = Json.Deserialize<FlightPage>(Json.Serialize(page));
            Yes(copy.Total == 51 && copy.Page == 2 && copy.PageSize == 50 && copy.Items.Count == 1, "flight pagination contract");
        }
        private static AirConditionerController Controller(Fake f) { return new AirConditionerController(f, "B1"); }
        private static CommandMessage C(ControlMode mode) { return new CommandMessage { RequestId = Guid.NewGuid().ToString(), Mode = mode, LeaseSeconds = 60 }; }
        private static void Yes(bool condition, string name) { _tests++; if (!condition) throw new Exception("FAILED: " + name); }
        private sealed class Fake : IIoController { public bool Di1; public bool Do1; public bool Do2; public bool Restarted; public bool ReadBridgeRunning() { return Di1; } public bool ReadOutput(int i) { return i == 1 ? Do1 : Do2; } public void WriteOutput(int i, bool v) { if (i == 1) Do1 = v; else if (i == 2) Do2 = v; } public void Restart() { Restarted = true; } }
        private sealed class Configs : IBridgeConfigurationProvider { public IList<BridgeConfiguration> GetConfigurations() { return new List<BridgeConfiguration> { new BridgeConfiguration { BridgeId = "277A", StandId = "277", TransportMethod = "serial port", IpAddress = "10.1.2.82" } }; } public BridgeConfiguration FindByIp(string ipAddress) { return GetConfigurations()[0]; } }
        private sealed class RuntimeStore : IBridgeRuntimeStore
        {
            public BridgeRuntimeRecord Open; public bool Completed; public long SavedSeconds; public long MonthlySavedSeconds; public string SavingMethod;
            public BridgeRuntimeRecord GetOpen(string bridgeId) { return Open; }
            public BridgeRuntimeRecord Start(string bridgeId, string standId, DateTime startUtc) { return Open = new BridgeRuntimeRecord { Id = "507f1f77bcf86cd799439011", BridgeId = bridgeId, StandId = standId, StartUtc = startUtc, Status = "running" }; }
            public void Complete(BridgeRuntimeRecord record, DateTime endUtc, bool abnormal, string abnormalReason) { Completed = true; Open = null; }
            public void AddMonthly(string bridgeId, string standId, int year, int month, long durationSeconds, int runCount, DateTime firstUtc, DateTime lastUtc) { }
            public void StartSaving(BridgeRuntimeRecord record, DateTime startUtc, string method, string reason, string commandId) { record.SavingStartedUtc = startUtc; record.SavingMethod = method; SavingMethod = method; }
            public void CompleteSaving(BridgeRuntimeRecord record, DateTime endUtc, string endSource, bool abnormal, string abnormalReason) { SavedSeconds += (long)(endUtc - record.SavingStartedUtc.Value).TotalSeconds; record.SavingStartedUtc = null; }
            public void AddMonthlySaving(string bridgeId, string standId, int year, int month, long durationSeconds, int savingCount, DateTime firstUtc, DateTime lastUtc) { MonthlySavedSeconds += durationSeconds; }
            public IList<BridgeRuntimeMonthlyRecord> GetMonthly(int year) { return new List<BridgeRuntimeMonthlyRecord>(); }
        }
    }
}

