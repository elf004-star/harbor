using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

namespace Harbor
{
    internal static class Checks
    {
        static void Expect(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        static void CheckSeats()
        {
            var low = new Device { Online = true, Key = 1, Priority = 0, Arrival = 1 };
            var first = new Device { Online = true, Key = 2, Arrival = 2 };
            var high = new Device { Online = false, Key = 3, Priority = 2, Arrival = 3 };
            var all = new[] { high, low, first };
            Expect(SeatAllocation.Calculate(all, 2, 8).Granted.SetEquals(new long[] {1,2}), "Offline client took a seat");
            high.Online = true;
            Expect(SeatAllocation.Calculate(all, 2, 8).Granted.SetEquals(new long[] {2,3}), "High priority did not preempt");
            high.Limit = 0;
            var paused = SeatAllocation.Calculate(all, 2, 8);
            Expect(paused.Granted.SetEquals(new long[] {1,2}) && paused.Waiting.Length == 0,
                "Paused device kept its seat or joined the waiting list");
            high.Limit = -1;
            high.Online = false;
            Expect(SeatAllocation.Calculate(all, 2, 8).Granted.Contains(1), "Waiting client did not resume");
            low.Priority = 1;
            Expect(SeatAllocation.Calculate(all, 1, 8).Granted.Single() == 1, "Equal priorities must preserve arrival order");
            var tied = new Device { Online = true, Key = 4, Arrival = 2 };
            var capped = SeatAllocation.Calculate(new[] { tied, first, low }, 6, 1);
            Expect(capped.Waiting.SequenceEqual(new long[] {2,4}), "Waiting order did not break an arrival tie by device key");
        }

        static Dictionary<string, object> PanelState(Manager manager)
        {
            return new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(manager.Snapshot(false, ""));
        }

        static IEnumerable<long> SeatKeys(Dictionary<string, object> result, string field)
        {
            return ((System.Collections.IEnumerable)result[field]).Cast<object>().Select(value => Convert.ToInt64(value));
        }

        static void CheckSeatPreview()
        {
            string dir = Path.Combine(Path.GetTempPath(), "Harbor-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                using (var app = new Manager(dir))
                {
                    var hotspot = new Hotspot { On = true, Capacity = 3 };
                    var high = new Peer { Key = 3, Name = "work", Ip = "" };
                    hotspot.Peers.AddRange(new[] {
                        new Peer { Key = 1, Name = "first", Ip = "" },
                        new Peer { Key = 2, Name = "second", Ip = "" }, high
                    });
                    app.Sync(hotspot, "");
                    app.Change(new Edit { action = "device", key = 3, alias = "", priority = 2, limit = -1 });
                    hotspot.Peers.Remove(high);
                    app.Sync(hotspot, "");

                    var edit = new Edit { action = "slots", slots = 1, followCapacity = false, request = 7 };
                    var json = new JavaScriptSerializer();
                    var preview = json.Deserialize<Dictionary<string, object>>(app.PreviewSlots(edit));
                    var current = PanelState(app);
                    Expect((string)preview["type"] == "slotsPreview" && (int)preview["request"] == 7 &&
                        (int)preview["slotRevision"] == (int)current["slotRevision"], "Preview did not identify its request and state");
                    Expect(SeatKeys(preview, "granted").SequenceEqual(new long[] {1}) &&
                        SeatKeys(preview, "waiting").SequenceEqual(new long[] {2}), "Preview did not show the expected queue");
                    Expect((int)current["slotSetting"] == 0, "Preview changed the saved quota");
                    app.Change(edit);
                    var saved = PanelState(app);
                    Expect(SeatKeys(saved, "granted").SequenceEqual(SeatKeys(preview, "granted")) &&
                        SeatKeys(saved, "waiting").SequenceEqual(SeatKeys(preview, "waiting")),
                        "Preview and save disagreed for the same devices");

                    hotspot.Peers.Add(high);
                    app.Sync(hotspot, "");
                    app.Change(edit);
                    var latest = PanelState(app);
                    Expect(SeatKeys(latest, "granted").SequenceEqual(new long[] {3}) &&
                        SeatKeys(latest, "waiting").SequenceEqual(new long[] {1,2}), "Save did not use the latest device state");

                    var draft = new Edit { action = "slots", slots = 2, followCapacity = false };
                    hotspot.Capacity = 1;
                    app.Sync(hotspot, "");
                    var reduced = json.Deserialize<Dictionary<string, object>>(app.PreviewSlots(draft));
                    Expect((int)reduced["slots"] == 1 && SeatKeys(reduced, "waiting").SequenceEqual(new long[] {1,2}),
                        "Out-of-range draft preview did not use available capacity");
                    bool rejected = false;
                    try { app.Change(draft); }
                    catch (ArgumentException) { rejected = true; }
                    Expect(rejected && (int)PanelState(app)["slotSetting"] == 1, "Save accepted a draft above the latest capacity");

                    hotspot.Capacity = 2;
                    app.Sync(hotspot, "");
                    app.Change(draft);
                    hotspot.Capacity = 3;
                    app.Sync(hotspot, "");
                    Expect((int)PanelState(app)["slotSetting"] == 2 && (int)PanelState(app)["slots"] == 2,
                        "A fixed draft turned into follow mode when capacity matched at save time");
                }
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        static void CheckSeatSettings()
        {
            string dir = Path.Combine(Path.GetTempPath(), "Harbor-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var hotspot = new Hotspot { On = true, Capacity = 8 };
            try
            {
                using (var app = new Manager(dir))
                {
                    app.Sync(hotspot, "");
                    app.Change(new Edit { action = "slots", slots = 6 });
                    Expect((int)PanelState(app)["slots"] == 6, "Fixed quota did not take effect");
                    hotspot.Capacity = 4;
                    app.Sync(hotspot, "");
                    Expect((int)PanelState(app)["slots"] == 4, "Fixed quota did not respect reduced capacity");
                    app.Change(new Edit { action = "slots" });
                    var combined = new Edit { action = "slots", slots = 2, newDeviceLimit = 0, autoPanel = true };
                    try
                    {
                        app.Change(combined, () => { throw new UnauthorizedAccessException(); });
                        throw new Exception("Startup failure was ignored");
                    }
                    catch (UnauthorizedAccessException) { }
                    Expect((int)PanelState(app)["slotSetting"] == 6, "Startup failure changed the quota");
                    Expect((int)PanelState(app)["newDeviceLimit"] == -1, "Startup failure changed the new device limit");
                    app.Sync(new Hotspot { On = false }, "");
                    bool applied = false;
                    app.Change(new Edit { action = "slots", autoHotspot = true }, () => applied = true);
                    Expect(applied, "Cannot enable automatic hotspot startup while offline");
                }
                using (var app = new Manager(dir))
                {
                    hotspot.Capacity = 8;
                    app.Sync(hotspot, "");
                    Expect((int)PanelState(app)["slotSetting"] == 6 && (int)PanelState(app)["slots"] == 6,
                        "Saving without editing replaced the original fixed quota");
                    app.Change(new Edit { action = "slots", followCapacity = true });
                }
                using (var app = new Manager(dir))
                {
                    hotspot.Capacity = 4;
                    app.Sync(hotspot, "");
                    Expect((int)PanelState(app)["slotSetting"] == 0 && (int)PanelState(app)["slots"] == 4,
                        "Saved follow-capacity setting lost its meaning after reload");
                    hotspot.Capacity = 8;
                    app.Sync(hotspot, "");
                    Expect((int)PanelState(app)["slots"] == 8, "Quota did not follow recovered capacity");
                }
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        static long DeviceNumber(Manager app, long key, string field)
        {
            var devices = (System.Collections.IEnumerable)PanelState(app)["devices"];
            foreach (Dictionary<string, object> device in devices)
                if (Convert.ToInt64(device["key"]) == key)
                    return Convert.ToInt64(device[field]);
            throw new Exception("Device not found: " + key);
        }

        static Dictionary<string, object> DeviceState(Manager app, long key)
        {
            var devices = (System.Collections.IEnumerable)PanelState(app)["devices"];
            foreach (Dictionary<string, object> device in devices)
                if (Convert.ToInt64(device["key"]) == key) return device;
            throw new Exception("Device not found: " + key);
        }

        static Edit DeviceEdit(long key, string alias, int priority, int limit)
        {
            return new Edit { action = "device", key = key, alias = alias, priority = priority, limit = limit };
        }

        static void CheckNewDeviceLimit()
        {
            string dir = Path.Combine(Path.GetTempPath(), "Harbor-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var hotspot = new Hotspot { On = true, Capacity = 4 };
            hotspot.Peers.Add(new Peer { Key = 1, Name = "", Ip = "" });
            try
            {
                File.WriteAllText(Path.Combine(dir, "devices.json"), "{\"Slots\":3,\"Devices\":[]}");
                using (var app = new Manager(dir))
                {
                    app.Sync(hotspot, "");
                    Expect(app.CurrentRules.Lanes[1].Kbps == -1, "Legacy settings restricted new devices");
                    app.Sync(new Hotspot { On = false }, "");
                    app.Change(new Edit { action = "slots", newDeviceLimit = 200 });
                    foreach (int bad in new[] { -2, 10000001 })
                    {
                        try
                        {
                            app.Change(new Edit { action = "slots", newDeviceLimit = bad });
                            throw new Exception("Invalid new device limit was accepted");
                        }
                        catch (ArgumentException) { }
                    }
                }
                using (var app = new Manager(dir))
                {
                    Expect((int)PanelState(app)["newDeviceLimit"] == 200 && (int)PanelState(app)["slotSetting"] == 3,
                        "Offline save lost the limit or changed the quota");
                    var rules = app.CurrentRules;
                    Expect(rules.Control && rules.BlockUntilSync(2) && !rules.BlockUntilSync(1) &&
                        !rules.BlockUntilSync(0xffffffffffffL), "Joining client policy confused new, known or broadcast traffic");
                    rules.Observed.Touch(2);
                    app.Sync(hotspot, "");
                    Expect(app.CurrentRules.Lanes[1].Kbps == -1 && app.CurrentRules.Lanes[2].Kbps == 200,
                        "Observed client did not receive its own limit");
                    app.Change(DeviceEdit(2, "", 1, 750));
                    app.Change(new Edit { action = "slots", newDeviceLimit = 0 });
                    hotspot.Peers.Add(new Peer { Key = 3, Name = "", Ip = "" });
                    app.Sync(hotspot, "");
                    var state = PanelState(app);
                    Expect(app.CurrentRules.Lanes[3].Kbps == 0 && !SeatKeys(state, "granted").Contains(3L) &&
                        !SeatKeys(state, "waiting").Contains(3L), "Paused new device took a seat or queued");
                }
                using (var app = new Manager(dir))
                {
                    app.Change(new Edit { action = "slots", newDeviceLimit = -1 });
                    Expect(app.CurrentRules.BlockUntilSync(3) && !app.CurrentRules.BlockUntilSync(4),
                        "Changing the default lifted an existing pause before reconnect");
                    hotspot.Peers.Add(new Peer { Key = 2, Name = "", Ip = "" });
                    hotspot.Peers.Add(new Peer { Key = 4, Name = "", Ip = "" });
                    app.Sync(hotspot, "");
                    var lanes = app.CurrentRules.Lanes;
                    Expect(lanes[2].Kbps == 750 && DeviceNumber(app, 3, "limit") == 0 && lanes[4].Kbps == -1,
                        "Reconnection overwrote a saved limit or applied a stale default");
                }
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        static void CheckRuleUpdates()
        {
            string dir = Path.Combine(Path.GetTempPath(), "Harbor-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var hotspot = new Hotspot { On = true, Capacity = 8 };
            var first = new Peer { Key = 1, Name = "one", Ip = "" };
            var second = new Peer { Key = 2, Name = "two", Ip = "" };
            hotspot.Peers.AddRange(new[] { first, second });
            try
            {
                using (var app = new Manager(dir))
                {
                    app.Sync(hotspot, "");
                    app.Change(new Edit { action = "slots", slots = 2, followCapacity = false });
                    app.Change(DeviceEdit(1, "", 1, 1000));
                    app.Change(DeviceEdit(2, "", 2, 1000));

                    Lane lane = app.CurrentRules.Lanes[1];
                    var sent = new List<string>();
                    long time = Ticks(1000);
                    lane.Submit(time, true, 2500, () => sent.Add("burst"), () => { throw new Exception("copied immediate"); });
                    lane.Submit(time, false, 1000, () => sent.Add("unexpected"), () => new byte[] { 11 });
                    Expect(sent.SequenceEqual(new[] { "burst" }) && lane.Kbps == 1000,
                        "Effective rule did not start with the granted device rate");
                    app.Sync(hotspot, "");
                    Expect(ReferenceEquals(lane, app.CurrentRules.Lanes[1]),
                        "Refreshing rules replaced the lane for the same effective rate");
                    app.Change(DeviceEdit(1, "renamed", 1, 1000));
                    Expect(ReferenceEquals(lane, app.CurrentRules.Lanes[1]),
                        "Editing a note replaced the lane for the same effective rate");
                    Expect(lane.Release(time, (frame, length, down) => sent.Add("released")) == 8 && sent.Count == 1,
                        "Same-rate update discarded queued frames or refilled credit");
                    Expect(lane.Release(Ticks(1008), (frame, length, down) => sent.Add("released")) == 100 &&
                        sent.SequenceEqual(new[] { "burst", "released" }),
                        "Preserved queue did not release at its original schedule");

                    long next = Ticks(2000);
                    sent.Clear();
                    Lane oldLane = app.CurrentRules.Lanes[1];
                    oldLane.Submit(next, true, 2500, () => sent.Add("burst"), () => null);
                    oldLane.Submit(next, false, 1000, () => sent.Add("unexpected"), () => new byte[] { 22 });
                    app.Change(DeviceEdit(1, "renamed", 1, 2000));
                    Lane faster = app.CurrentRules.Lanes[1];
                    Expect(!ReferenceEquals(oldLane, faster) && faster.Kbps == 2000,
                        "Changing the effective rate did not replace the lane");
                    Expect(faster.Release(Ticks(3000), (frame, length, down) => sent.Add("stale")) == 100 &&
                        sent.SequenceEqual(new[] { "burst" }), "Old queue survived a rate change");

                    app.Change(DeviceEdit(1, "renamed", 1, 1000));
                    sent.Clear();
                    Lane granted = app.CurrentRules.Lanes[1];
                    long seatTime = Ticks(4000);
                    granted.Submit(seatTime, true, 2500, () => sent.Add("burst"), () => null);
                    granted.Submit(seatTime, true, 1000, () => sent.Add("unexpected"), () => new byte[] { 33 });
                    app.Change(new Edit { action = "slots", slots = 1, followCapacity = false });
                    Lane blocked = app.CurrentRules.Lanes[1];
                    Expect(!ReferenceEquals(granted, blocked) && blocked.Kbps == 0,
                        "Losing a seat did not replace the lane with a blocking rule");
                    int blockedSends = 0, blockedCopies = 0;
                    blocked.Submit(seatTime, true, 100, () => blockedSends++, () => { blockedCopies++; return null; });
                    Expect(blocked.Release(Ticks(5000), (frame, length, down) => blockedSends++) == 100 &&
                        blockedSends == 0 && blockedCopies == 0 && sent.SequenceEqual(new[] { "burst" }),
                        "Losing a seat did not stop traffic or discard the old queue");

                    app.Change(new Edit { action = "slots", slots = 2, followCapacity = false });
                    app.Change(DeviceEdit(1, "renamed", 1, 0));
                    Lane paused = app.CurrentRules.Lanes[1];
                    Expect(paused.Kbps == 0, "Paused device did not receive a blocking rule");
                    paused.Submit(seatTime, true, 100, () => blockedSends++, () => { blockedCopies++; return null; });
                    Expect(blockedSends == 0 && blockedCopies == 0, "Paused device forwarded or copied traffic");

                    app.Change(DeviceEdit(1, "renamed", 1, -1));
                    Lane free = app.CurrentRules.Lanes[1];
                    int freeSends = 0;
                    free.Submit(seatTime, false, 500, () => freeSends++, () => { blockedCopies++; return null; });
                    Expect(free.Kbps == -1 && freeSends == 1 && blockedCopies == 0,
                        "Granted unrestricted device did not forward immediately");

                    app.Tick();
                    long beforeDown = DeviceNumber(app, 1, "down");
                    long beforeUp = DeviceNumber(app, 1, "up");
                    sent.Clear();
                    app.Change(DeviceEdit(1, "renamed", 1, 1000));
                    long offlineTime = Ticks(6000);
                    Lane offlineLane = app.CurrentRules.Lanes[1];
                    offlineLane.Submit(offlineTime, true, 2500, () => sent.Add("burst"), () => null);
                    offlineLane.Submit(offlineTime, false, 1000, () => sent.Add("unexpected"), () => new byte[] { 44 });
                    hotspot.Peers.Remove(first);
                    app.Sync(hotspot, "");
                    Expect(!app.CurrentRules.Lanes.ContainsKey(1), "Offline device kept a lane");
                    hotspot.Peers.Add(first);
                    app.Sync(hotspot, "");
                    Lane reconnected = app.CurrentRules.Lanes[1];
                    Expect(!ReferenceEquals(offlineLane, reconnected) &&
                        reconnected.Release(Ticks(7000), (frame, length, down) => sent.Add("stale")) == 100 &&
                        sent.SequenceEqual(new[] { "burst" }),
                        "Offline device reused its old queue after reconnecting");
                    app.Tick();
                    Expect(DeviceNumber(app, 1, "down") == beforeDown + 2500 &&
                        DeviceNumber(app, 1, "up") == beforeUp,
                        "Rule changes lost or double counted accumulated traffic");
                    app.Tick();
                    Expect(DeviceNumber(app, 1, "down") == beforeDown + 2500 &&
                        DeviceNumber(app, 1, "up") == beforeUp,
                        "Sampling accumulated traffic twice");
                    reconnected.Submit(Ticks(8000), false, 500, () => freeSends++, () => null);
                    app.Tick();
                    Expect(DeviceNumber(app, 1, "down") == beforeDown + 2500 &&
                        DeviceNumber(app, 1, "up") == beforeUp + 500,
                        "New traffic after reconnecting was not accumulated with earlier usage");
                }
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        static void CheckPacing()
        {
            var blockedMeter = new Meter();
            var blocked = new Lane(blockedMeter, 0);
            int blockedSends = 0, blockedCopies = 0;
            blocked.Submit(0, true, 1250, () => blockedSends++, () => { blockedCopies++; return new byte[1250]; });
            blocked.Release(0, (frame, length, down) => blockedSends++);
            Expect(blockedSends == 0 && blockedCopies == 0 && blockedMeter.Down == 0 && blockedMeter.Up == 0,
                "Paused traffic was sent, copied or metered");

            var freeMeter = new Meter();
            var free = new Lane(freeMeter, -1);
            int freeSends = 0, freeCopies = 0;
            free.Submit(0, false, 1514, () => freeSends++, () => { freeCopies++; return new byte[1514]; });
            Expect(freeSends == 1 && freeCopies == 0 && freeMeter.Up == 1514 && freeMeter.Down == 0,
                "Unrestricted traffic was not forwarded and metered without copying");
            free.Observe(true, 64);
            free.Observe(false, 96);
            Expect(freeMeter.Down == 64 && freeMeter.Up == 1610, "Listen observation was not metered by direction");

            var burstMeter = new Meter();
            var burstLane = new Lane(burstMeter, 1000);
            var log = new List<string>();
            int copies = 0;
            byte[] queuedUp = { 1 }, queuedDown = { 2 };
            burstLane.Submit(0, true, 1250, () => log.Add("first:D:1250"), () => { copies++; return null; });
            burstLane.Submit(0, false, 1250, () => log.Add("second:U:1250"), () => { copies++; return null; });
            Expect(log.SequenceEqual(new[] { "first:D:1250", "second:U:1250" }) && copies == 0 &&
                burstMeter.Down == 1250 && burstMeter.Up == 1250,
                "Short burst was not sent immediately in arrival order without copying");
            burstLane.Submit(0, false, 800, () => log.Add("unexpected"), () => { copies++; return queuedUp; });
            burstLane.Submit(0, true, 1000, () => log.Add("unexpected"), () => { copies++; return queuedDown; });
            Expect(copies == 2 && burstMeter.Down == 1250 && burstMeter.Up == 1250,
                "Queued frames were metered or copied when they should not be");
            Action<byte[], int, bool> release = (frame, length, down) =>
                log.Add(frame[0] + ":" + (down ? "D" : "U") + ":" + length);
            Expect(burstLane.Release(0, release) == 7 && log.Count == 2, "Queue released before credit was available");
            Expect(burstLane.Release(Ticks(7), release) == 8 &&
                log.SequenceEqual(new[] { "first:D:1250", "second:U:1250", "1:U:800" }) &&
                burstMeter.Up == 2050 && burstMeter.Down == 1250,
                "Cross-direction FIFO order or timing was wrong after first release");
            Expect(burstLane.Release(Ticks(15), release) == 100 &&
                log.SequenceEqual(new[] { "first:D:1250", "second:U:1250", "1:U:800", "2:D:1000" }) &&
                burstMeter.Down == 2250 && burstMeter.Up == 2050,
                "Second queued frame was not released once or metered correctly");
            Expect(burstLane.Release(Ticks(20), release) == 100 && log.Count == 4 && copies == 2,
                "Queue released a frame twice or retried a sent frame");

            var immediateFailureMeter = new Meter();
            var immediateFailure = new Lane(immediateFailureMeter, 1000);
            int failedImmediateAttempts = 0, failedCopies = 0;
            Exception immediateError = null;
            try
            {
                immediateFailure.Submit(0, true, 1000, () => {
                    failedImmediateAttempts++;
                    throw new InvalidOperationException("forward failed");
                }, () => { failedCopies++; return new byte[1000]; });
            }
            catch (InvalidOperationException ex) { immediateError = ex; }
            Expect(immediateError != null && failedImmediateAttempts == 1 && failedCopies == 0 &&
                immediateFailureMeter.Down == 0 && immediateFailureMeter.Up == 0 &&
                immediateFailure.Release(Ticks(1000), (frame, length, down) => failedImmediateAttempts++) == 100 &&
                failedImmediateAttempts == 1, "Failed immediate send was metered, queued or retried");

            var failureMeter = new Meter();
            var failing = new Lane(failureMeter, 1000);
            int immediateSends = 0, attempts = 0;
            failing.Submit(0, true, 2500, () => immediateSends++, () => null);
            failing.Submit(0, false, 1000, () => immediateSends++, () => new byte[] { 9 });
            Exception failure = null;
            try
            {
                failing.Release(Ticks(8), (frame, length, down) => {
                    attempts++;
                    throw new InvalidOperationException("send failed");
                });
            }
            catch (InvalidOperationException ex) { failure = ex; }
            Expect(failure != null && failure.Message == "send failed" && attempts == 1 &&
                immediateSends == 1 && failureMeter.Down == 2500 && failureMeter.Up == 0,
                "Failed expiry send was swallowed, metered or retried");
            Expect(failing.Release(Ticks(100), (frame, length, down) => attempts++) == 100 && attempts == 1,
                "Failed frame stayed queued for retry");

            var fullMeter = new Meter();
            var full = new Lane(fullMeter, 1);
            int fullSends = 0, fullCopies = 0;
            full.Submit(0, true, 1536, () => fullSends++, () => { fullCopies++; return null; });
            for (int i = 0; i < 6; i++)
                full.Submit(0, false, 1024, () => fullSends++, () => { fullCopies++; return new byte[] { (byte)i }; });
            full.Submit(0, false, 1, () => fullSends++, () => { fullCopies++; return new byte[] { 99 }; });
            Expect(fullSends == 1 && fullCopies == 6 && fullMeter.Down == 1536 && fullMeter.Up == 0,
                "Full queue accepted or metered a dropped frame");
            int released = 0;
            Expect(full.Release(Ticks(8192), (frame, length, down) =>
                { if (down) fullSends++; else released++; }) == 8192 &&
                released == 1 && fullMeter.Up == 1024 && fullMeter.Down == 1536,
                "Queued frame release count or metering was wrong at full capacity");

            var firstMeter = new Meter();
            var firstLane = new Lane(firstMeter, 1000);
            var otherMeter = new Meter();
            var other = new Lane(otherMeter, 1000);
            int firstSends = 0, otherSends = 0;
            firstLane.Submit(0, true, 2500, () => firstSends++, () => null);
            firstLane.Submit(0, false, 1000, () => firstSends++, () => new byte[] { 7 });
            other.Submit(0, true, 1000, () => otherSends++, () => null);
            Expect(firstSends == 1 && otherSends == 1 && firstMeter.Down == 2500 &&
                firstMeter.Up == 0 && otherMeter.Down == 1000 && otherMeter.Up == 0,
                "Device quotas were not independent");

            var simMeter = new Meter();
            var sim = new Lane(simMeter, 1000);
            long downSent = 0, upSent = 0;
            int lastSeq = -1;
            bool ordered = true;
            Action<int, bool, int> record = (seq, down, length) => {
                if (seq <= lastSeq) ordered = false;
                lastSeq = seq;
                if (down) downSent += length; else upSent += length;
            };
            for (int ms = 0; ms < 10000; ms++)
            {
                long now = Ticks(ms);
                bool down = ms % 2 == 0;
                int seq = ms;
                byte[] data = new byte[1250];
                BitConverter.GetBytes(seq).CopyTo(data, 0);
                sim.Submit(now, down, 1250, () => record(seq, down, 1250), () => data);
                sim.Release(now, (frame, length, direction) =>
                    record(BitConverter.ToInt32(frame, 0), direction, length));
            }
            long totalSent = downSent + upSent;
            Expect(ordered && downSent > 0 && upSent > 0 &&
                simMeter.Down == downSent && simMeter.Up == upSent,
                "Interleaved simulation lost FIFO order or diverged from directional metering");
            Expect(totalSent >= 1248750 && totalSent <= 1252500, "Rate outside 1 Mbps plus initial burst");
            Console.WriteLine("Simulated 1 Mbps / 10 s: {0} bytes", totalSent);
        }

        static long Ticks(double milliseconds)
        {
            return (long)(milliseconds * Stopwatch.Frequency / 1000.0);
        }

        static AddressPool TestPool()
        {
            return new AddressPool(AddressPool.Parse("192.0.2.1"), 0xffffff00, new byte[] { 2,0,0,0,0,1 });
        }

        static byte[] Client(byte id, byte type, byte requested, bool renew)
        {
            // Direct DHCP test fixture, never transmitted to a network.
            byte[] frame = new byte[342];
            for (int i = 0; i < 6; i++) frame[i] = 255;
            frame[6] = frame[70] = 2;
            frame[11] = frame[75] = id;
            frame[12] = 8;
            frame[14] = 0x45;
            frame[16] = 1; frame[17] = 72;
            frame[23] = 17;
            for (int i = 30; i < 34; i++) frame[i] = 255;
            frame[35] = 68; frame[37] = 67;
            frame[38] = 1; frame[39] = 52;
            frame[42] = frame[43] = 1; frame[44] = 6;
            frame[46] = 17; frame[49] = 52;
            if (renew)
            {
                frame[26] = frame[54] = 192;
                frame[28] = frame[56] = 2;
                frame[29] = frame[57] = requested;
            }
            else frame[52] = 128;
            byte[] options = {99,130,83,99,53,1,type,61,7,1,2,0,0,0,0,id,255};
            options.CopyTo(frame, 278);
            if (!renew && requested != 0)
                new byte[] {50,4,192,0,2,requested,255}.CopyTo(frame, 294);
            return frame;
        }

        static int Sum(byte[] frame, int begin, int end)
        {
            int sum = 0;
            for (int i = begin; i < end; i++)
                sum += frame[i] << (((i - begin) % 2 == 0) ? 8 : 0);
            while (sum > 65535) sum = (sum & 65535) + (sum >> 16);
            return sum;
        }

        static void CheckDhcp()
        {
            var pool = TestPool();
            var book = new LeaseBook();
            const long key = 0x02000000002a;
            uint ip = AddressPool.Parse("192.0.2.100");
            var service = new Dhcp(pool, book, new Dictionary<long,uint> { {key, ip} });
            byte[] reply;
            Expect(service.Handle(Client(42,1,0,false), false, out reply), "Reserved discovery ignored");
            Expect(reply[284] == 2 && AddressPool.Read(reply, 58) == ip && reply[46] == 17 && reply[49] == 52,
                "Missing offer address or transaction ID");
            Expect(reply[291] == 61 && reply[299] == 42 && AddressPool.Read(reply, 30) == uint.MaxValue,
                "Client ID or broadcast handling failed");
            Expect(Sum(reply, 14, 34) == 65535 && (Sum(reply, 26, reply.Length) + 17 + reply.Length - 34) % 65535 == 0,
                "Invalid reply checksums");
            Expect(service.Handle(Client(42,3,33,false), false, out reply) && reply[284] == 6, "Old address accepted");
            Expect(service.Handle(Client(42,3,100,false), false, out reply) && reply[284] == 5, "No lease confirmation");
            Expect(service.Handle(Client(42,3,100,true), false, out reply) && reply[284] == 5 &&
                AddressPool.Read(reply, 30) == ip && reply[5] == 42, "Unicast renewal failed");
            Expect(!service.Handle(Client(43,1,0,false), false, out reply), "Unmanaged client captured");
            byte[] malformed = Client(42,1,0,false);
            malformed[283] = 254;
            Expect(!service.Handle(malformed, false, out reply), "Malformed option accepted");
            byte[] foreign = Client(42,3,100,false);
            new byte[] {54,4,192,0,2,2,255}.CopyTo(foreign,300);
            Expect(!service.Handle(foreign,false,out reply), "Another server's request accepted");
            byte[] otherMac = Client(42,1,0,false);
            otherMac[11] = 43;
            Expect(!service.Handle(otherMac,false,out reply), "Mismatched hardware identity");

            var windows = new Dhcp(pool, new LeaseBook(),
                new Dictionary<long,uint> { { key+1, ip }, { key+2, ip+1 } });
            byte[] offer;
            windows.Handle(Client(44,1,0,false),false,out offer);
            Expect(!service.Handle(offer,true,out reply) && !service.Handle(Client(44,3,101,false),false,out reply),
                "Windows must keep its normal lease exchange");
            windows.Handle(Client(43,1,0,false),false,out offer);
            Expect(service.Handle(offer,true,out reply) && reply == null, "Duplicate Windows offer leaked");
            Expect(service.Handle(Client(43,1,0,false),false,out reply) && AddressPool.Read(reply,58) != ip,
                "No free fallback for a conflicting Windows offer");
            service.Handle(Client(42,4,100,false), false, out reply);
            Expect(!service.Handle(Client(42,1,0,false),false,out reply), "Declined address offered again");
            pool.Observe(ip, key+1);
            var conflict = new Dhcp(pool, new LeaseBook(), new Dictionary<long,uint> { { key, ip } });
            Expect(!conflict.Handle(Client(42,1,0,false),false,out reply), "Busy address offered");
            Console.WriteLine("DHCP offer, confirmation, renewal, validation, conflict and fallback passed");
        }

        static void CheckObservedClients()
        {
            long now = Manager.Now;
            var seen = new ObservedClients();
            seen.Touch(0, 0);
            seen.Touch(0x010000000001L, 0);
            seen.Touch(42, AddressPool.Parse("192.0.2.100"), now);
            var active = seen.Active(now, ObservedClients.Timeout);
            Expect(active.Length == 1 && active[0].Key == 42 && active[0].Ip == "192.0.2.100",
                "Observed clients did not keep the valid MAC and lease address");
            Expect(seen.Active(now + ObservedClients.Timeout + 1, ObservedClients.Timeout).Length == 0,
                "Expired observed client stayed online");

            var pool = TestPool();
            const long key = 0x02000000002a;
            uint ip = AddressPool.Parse("192.0.2.100");
            var tracked = new ObservedClients();
            byte[] reply;
            var service = new Dhcp(pool, new LeaseBook(), new Dictionary<long,uint> { {key, ip} }, tracked);
            Expect(service.Handle(Client(42,3,100,false), false, out reply) && reply[284] == 5,
                "Reserved DHCP reply failed");
            var recorded = tracked.Active(Manager.Now, ObservedClients.Timeout);
            Expect(recorded.Length == 1 && recorded[0].Key == key && recorded[0].Ip == "192.0.2.100",
                "Locally answered DHCP client was not observed");

            string dir = Path.Combine(Path.GetTempPath(), "Harbor-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var fake = new Hotspot { On = true, Capacity = 8, Pool = TestPool() };
            try
            {
                using (var app = new Manager(dir))
                {
                    fake.Peers.Add(new Peer { Key = 42, Ip = "192.0.2.3", Name = "mac" });
                    app.Sync(fake, "");
                    app.Change(new Edit { action = "device", key = 42, alias = "", priority = 2, limit = 5000, fixedIp = "192.0.2.3" });
                    fake.Peers.Clear();
                    app.Sync(fake, "");
                    Expect(!(bool)DeviceState(app, 42)["online"], "Fixture expected Windows to miss the client");
                    app.CurrentRules.Observed.Touch(42, AddressPool.Parse("192.0.2.3"));
                    app.Sync(fake, "");
                    var state = DeviceState(app, 42);
                    Expect((bool)state["online"] && (string)state["ip"] == "192.0.2.3",
                        "Locally observed client did not return to the online list");
                    fake.Peers.Add(new Peer { Key = 42, Ip = "192.0.2.3", Name = "mac" });
                    app.Sync(fake, "");
                    fake.Peers.Clear();
                    app.Sync(fake, "");
                    Expect(!(bool)DeviceState(app, 42)["online"] && !app.CurrentRules.Lanes.ContainsKey(42),
                        "A device that left the Windows hotspot list stayed online because of older traffic");
                    app.CurrentRules.Observed.Touch(42, AddressPool.Parse("192.0.2.3"));
                    app.Sync(fake, "");
                    state = DeviceState(app, 42);
                    Expect((bool)state["online"], "Fresh hotspot traffic did not bring the device back online");
                    Expect((string)state["fixedIpState"] == "unconfirmed" && (string)state["currentIp"] == "",
                        "A DHCP address in the device snapshot was treated as confirmed");
                    fake.Pool.Observe(AddressPool.Parse("192.0.2.3"), 42);
                    app.Sync(fake, "");
                    state = DeviceState(app, 42);
                    Expect((string)state["fixedIpState"] == "matched" && (string)state["currentIp"] == "192.0.2.3",
                        "A neighbor did not confirm the reservation while the driver was unavailable");
                    fake.Pool.Observe(AddressPool.Parse("192.0.2.4"), 42);
                    app.Sync(fake, "");
                    state = DeviceState(app, 42);
                    Expect((string)state["fixedIpState"] == "matched" && (string)state["currentIp"] == "",
                        "A matching address among several neighbors was not recognized correctly");
                    fake.Pool = TestPool();
                    fake.Pool.Observe(AddressPool.Parse("192.0.2.4"), 42);
                    app.Sync(fake, "");
                    state = DeviceState(app, 42);
                    Expect((string)state["fixedIpState"] == "renew" && (string)state["currentIp"] == "192.0.2.4",
                        "The unique current address did not indicate that the device needs to renew");
                    Lane lane;
                    Expect(app.CurrentRules.Lanes.TryGetValue(42, out lane) && lane.Kbps == 5000,
                        "Observed client did not receive its traffic lane");
                    app.CurrentRules.Observed.Touch(42, 0, Manager.Now - ObservedClients.Timeout - 1);
                    app.Sync(fake, "");
                    Expect(!(bool)DeviceState(app, 42)["online"] && !app.CurrentRules.Lanes.ContainsKey(42),
                        "Observed client did not go offline after inactivity");
                }
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        static void CheckAddressSaveAfterOffer()
        {
            string dir = Path.Combine(Path.GetTempPath(), "Harbor-" + Guid.NewGuid());
            Directory.CreateDirectory(dir);
            const long key = 0x02000000002a;
            const long other = key + 1;
            const string address = "192.0.2.100";
            try
            {
                using (var app = new Manager(dir))
                {
                    var hotspot = new Hotspot { On = true, Capacity = 8, Pool = TestPool() };
                    hotspot.Peers.Add(new Peer { Key = key, Name = "", Ip = "" });
                    app.Sync(hotspot, "");
                    var edit = DeviceEdit(key, "", 1, -1);
                    edit.fixedIp = address;
                    Expect(PreviewReason(app, edit) == "None", "Preflight rejected an available address");
                    var dhcp = app.CurrentRules.Reservations;
                    Expect(dhcp != null, "Windows allocations went untracked before the first reservation");
                    var windows = new Dhcp(hotspot.Pool, new LeaseBook(),
                        new Dictionary<long, uint> { { other, AddressPool.Parse(address) } });
                    byte[] offer, reply;
                    windows.Handle(Client(43, 1, 0, false), false, out offer);
                    Expect(!dhcp.Handle(offer, true, out reply), "Windows could not allocate an available address");
                    Expect(PreviewReason(app, edit) == "Offer", "Preflight did not distinguish an Offer from a conflict");
                    try { app.Change(edit); throw new Exception("Save took an address already offered by Windows"); }
                    catch (ArgumentException) { }
                    Expect((string)DeviceState(app, key)["fixedIp"] == "", "Rejected save changed the reservation");
                    dhcp.Handle(Client(43, 7, 100, true), false, out reply);
                    app.Change(edit);
                    Expect(dhcp.Handle(offer, true, out reply), "A packet using prior rules bypassed the saved reservation");
                }
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        static string PreviewReason(Manager app, Edit edit)
        {
            return (string)new JavaScriptSerializer()
                .Deserialize<Dictionary<string, object>>(app.PreviewFixedIp(edit))["reason"];
        }

        static void CheckDuplicateReservations()
        {
            const long first = 0x02000000002a, second = first + 1;
            const string address = "192.0.2.254";
            uint ip = AddressPool.Parse(address);
            string dir = Path.Combine(Path.GetTempPath(), "Harbor-" + Guid.NewGuid());
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, "devices.json");
            try
            {
                var json = new JavaScriptSerializer();
                var old = new History { Devices = new List<Device> {
                    new Device { Key = first, FixedIp = address }, new Device { Key = second, FixedIp = address }
                } };
                File.WriteAllText(file, json.Serialize(old));
                using (var app = new Manager(dir))
                {
                    var hotspot = new Hotspot { On = true, Capacity = 8, Pool = TestPool() };
                    app.Sync(hotspot, "");
                    foreach (long key in new[] { first, second })
                    {
                        var d = DeviceState(app, key);
                        Expect((string)d["fixedIpState"] == "conflict" && (string)d["addressReason"] == "Reserved" &&
                            (string)d["fixedIp"] == address, "Duplicate history did not retain and report both reservations");
                    }
                    var service = app.CurrentRules.Reservations;
                    var windows = new Dhcp(hotspot.Pool, new LeaseBook(),
                        new Dictionary<long, uint> { { first, ip }, { second + 1, ip - 1 } });
                    byte[] frame, reply;
                    windows.Handle(Client(42, 1, 0, false), false, out frame);
                    Expect(service.Handle(frame, true, out reply), "Windows Offer bypassed the duplicate reservations");
                    service.Handle(Client(42, 4, 253, false), false, out reply);
                    var fallback = DeviceEdit(second, "", 1, -1);
                    fallback.fixedIp = "192.0.2.253";
                    Expect(PreviewReason(app, fallback) == "None", "An unsent fallback address accepted a DECLINE");
                    Expect(service.Handle(Client(42, 1, 0, false), false, out reply) &&
                        AddressPool.Read(reply, 58) == ip - 1, "Temporary allocation did not use the free address");

                    hotspot.Pool.Observe(ip, first);
                    app.Sync(hotspot, "");
                    Expect(!service.Handle(Client(42, 3, 254, true), false, out reply),
                        "A confirmed Windows renewal did not reach Windows");
                    windows.Handle(Client(42, 3, 254, true), false, out frame);
                    Expect(!service.Handle(frame, true, out reply), "Confirmed Windows renewal was blocked");
                    Array.Clear(frame, 54, 4);
                    Expect(!service.Handle(frame, true, out reply),
                        "A Windows ACK with a zero ciaddr blocked the confirmed device's renewal");
                    frame[46]++;
                    Expect(service.Handle(frame, true, out reply),
                        "A Windows ACK without any matching renewal bypassed the duplicate reservations");

                    var edit = DeviceEdit(second, "rename", 1, -1);
                    app.Change(edit);
                    edit.fixedIp = "";
                    app.Change(edit);
                    Expect((string)DeviceState(app, first)["fixedIpState"] == "matched",
                        "Remaining reservation did not recover when the duplicate was cleared");
                }
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        static void CheckReservationLeaseLifetime()
        {
            const long first = 0x02000000002a, second = first + 1;
            const string address = "192.0.2.100";
            uint ip = AddressPool.Parse(address);
            long now = Manager.Now;
            string dir = Path.Combine(Path.GetTempPath(), "Harbor-" + Guid.NewGuid());
            Directory.CreateDirectory(dir);
            try
            {
                using (var app = new Manager(dir, () => now))
                {
                    var hotspot = new Hotspot { On = true, Capacity = 8, Pool = TestPool() };
                    hotspot.Peers.Add(new Peer { Key = first, Name = "", Ip = "" });
                    hotspot.Peers.Add(new Peer { Key = second, Name = "", Ip = "" });
                    app.Sync(hotspot, "");
                    var edit = DeviceEdit(first, "", 1, -1);
                    edit.fixedIp = address;
                    app.Change(edit);
                    var service = app.CurrentRules.Reservations;
                    byte[] frame, reply;
                    Expect(service.Handle(Client(42, 3, 100, false), false, out reply) && reply[284] == 5,
                        "Could not obtain the lease to protect");
                    edit.fixedIp = "192.0.2.101";
                    app.Change(edit);
                    hotspot.Pool.Observe(ip, first);
                    app.Sync(hotspot, "");
                    Expect(service.Handle(Client(42, 3, 100, true), false, out reply) && reply[284] == 6,
                        "Renewing the observed old address did not trigger a move to the usable reservation");
                    hotspot.Pool = TestPool();
                    app.Sync(hotspot, "");
                    Expect(service.Handle(Client(42, 1, 0, false), false, out reply) &&
                        AddressPool.Read(reply, 58) == ip + 1, "Changed reservation was not offered");
                    edit.fixedIp = "";
                    app.Change(edit);
                    edit.key = second;
                    edit.fixedIp = address;
                    Expect(PreviewReason(app, edit) == "Lease", "A new Offer or clearing the last reservation erased the old lease");
                    var windows = new Dhcp(hotspot.Pool, new LeaseBook(),
                        new Dictionary<long, uint> { { second, ip } });
                    windows.Handle(Client(43, 1, 0, false), false, out frame);
                    Expect(service.Handle(frame, true, out reply), "Windows could reassign the protected lease");
                    app.Sync(null, "temporary failure");
                    Expect(PreviewReason(app, edit) == "NetworkUnavailable" && service.Handle(frame, true, out reply),
                        "Transient read failure did not pause preflight while preserving DHCP protection");
                    var noNeighbors = new Hotspot { On = true, Capacity = 8, Pool =
                        new AddressPool(hotspot.Pool.Gateway, hotspot.Pool.Mask, hotspot.Pool.Hardware, false) };
                    app.Sync(noNeighbors, "");
                    Expect(PreviewReason(app, edit) == "NetworkUnavailable" && service.Handle(frame, true, out reply),
                        "Neighbor read failure was treated as an empty neighbor table");
                    app.Sync(hotspot, "");
                    Expect(PreviewReason(app, edit) == "Lease", "Transient read failure discarded an active lease");
                    var changedGateway = new Hotspot { On = true, Capacity = 8, Pool =
                        new AddressPool(hotspot.Pool.Gateway + 1, hotspot.Pool.Mask, hotspot.Pool.Hardware) };
                    app.Sync(changedGateway, "");
                    Expect(PreviewReason(app, edit) == "Lease", "Gateway change within the subnet discarded an active lease");
                    app.Sync(hotspot, "");
                    now += 61000;
                    Expect(PreviewReason(app, edit) == "Lease", "An Offer timeout shortened the old lease");
                    service.Handle(Client(42, 7, 100, true), false, out reply);
                    Expect(PreviewReason(app, edit) == "None" && !service.Handle(frame, true, out reply),
                        "Released lease prevented Windows from allocating the address");

                    service.Handle(Client(43, 4, 100, false), false, out reply);
                    Expect(PreviewReason(app, edit) == "Declined", "Associated DECLINE did not protect the address");
                    now += 599999;
                    Expect(PreviewReason(app, edit) == "Declined", "DECLINE protection ended early");
                    now++;
                    Expect(PreviewReason(app, edit) == "None", "DECLINE protection did not end after ten minutes");
                    service.Handle(Client(43, 4, 100, false), false, out reply);
                    Expect(PreviewReason(app, edit) == "None", "An unassociated DECLINE held the address");

                    edit.key = first;
                    app.Change(edit);
                    service.Handle(Client(42, 3, 100, false), false, out reply);
                    edit.fixedIp = "";
                    app.Change(edit);
                    edit.key = second;
                    edit.fixedIp = address;
                    now += 3600000;
                    Expect(PreviewReason(app, edit) == "None" && !service.Handle(frame, true, out reply),
                        "Expired lease prevented Windows from allocating the address");
                    edit.key = first;
                    Expect(PreviewReason(app, edit) == "Offer", "Fixture expected a new Windows Offer");
                    app.Sync(new Hotspot { On = false }, "");
                    app.Sync(hotspot, "");
                    Expect(PreviewReason(app, edit) == "None", "Confirmed shutdown kept the last session's Offer");

                    service.Handle(frame, true, out reply);
                    app.Sync(null, "temporary failure");
                    var changed = new Hotspot { On = true, Capacity = 8, Pool =
                        new AddressPool(ip + 1, 0xffffff80, hotspot.Pool.Hardware) };
                    app.Sync(changed, "");
                    Expect(PreviewReason(app, edit) == "None", "Changed subnet inherited a prior session's Offer");
                }
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        static void CheckStorage()
        {
            string dir = Path.Combine(Path.GetTempPath(), "Harbor-" + Guid.NewGuid());
            Directory.CreateDirectory(dir);
            try
            {
                var fake = new Hotspot { On = true, Capacity = 8, Pool = TestPool() };
                fake.Peers.Add(new Peer { Key = 42, Ip = "192.0.2.3", Name = "guest" });
                fake.Pool.Observe(AddressPool.Parse("192.0.2.77"), 43);
                using (var app = new Manager(dir))
                {
                    app.Sync(fake, "");
                    var json = new JavaScriptSerializer();
                    app.Change(json.Deserialize<Edit>(@"{""action"":""device"",""key"":42,""alias"":""work"",""priority"":2,""limit"":0}"));
                    app.Change(new Edit { action = "slots", slots = 3 });
                    var edit = new Edit { action = "device", key = 42, alias = "work", priority = 2, limit = 0 };
                    var invalid = new Dictionary<string, string> {
                        { "192.0.2.0", "SubnetBoundary" }, { "192.0.2.1", "Gateway" }, { "192.0.2.255", "SubnetBoundary" },
                        { "192.0.2.77", "Neighbor" }, { "192.0.3.8", "OutsideSubnet" },
                        { "192.0.2.01", "InvalidAddress" }, { "junk", "InvalidAddress" }
                    };
                    foreach (var pair in invalid)
                    {
                        edit.fixedIp = pair.Key;
                        Expect(PreviewReason(app, edit) == pair.Value, "Preflight gave the wrong reason for " + pair.Key);
                        try { app.Change(edit); throw new Exception("Invalid IP accepted: " + pair.Key); }
                        catch (ArgumentException) { }
                    }
                    edit.fixedIp = "192.0.2.3";
                    app.Change(edit);
                    bool rejected = false;
                    try { app.Change(new Edit { action = "slots", slots = 0 }); }
                    catch (ArgumentException) { rejected = true; }
                    Expect(rejected, "Invalid seat count accepted");
                }
                var history = new JavaScriptSerializer().Deserialize<History>(File.ReadAllText(Path.Combine(dir,"devices.json")));
                var saved = history.Devices.Single();
                Expect(saved.FixedIp == "192.0.2.3", "Reservation not saved");
                Expect(saved.Limit == 0 && saved.Priority == 2 && history.Slots == 3, "Rule round trip failed");
                saved.Meter.Add(true, 8192);
                saved.Meter.Add(false, 750);
                saved.Sample(1);
                saved.Sample(1);
                Expect(saved.Down == 8192 && saved.Up == 750 && saved.Rx == 0 && saved.TodayDown == 8192, "Meter double counted");
                using (var again = new Manager(dir))
                {
                    fake.Pool = TestPool();
                    fake.Peers[0].Ip = "192.0.2.2";
                    again.Sync(fake, "");
                    string snapshot = again.Snapshot(false, "");
                    Expect(snapshot.Contains("work") && snapshot.Contains("192.0.2.2"), "Rule lost on IP change");
                    Expect(snapshot.Contains("192.0.2.3"), "Reservation lost on restart");
                    fake.Peers.Add(new Peer {Key=43, Ip="192.0.2.77", Name="other"});
                    again.Sync(fake, "");
                    var edit = new Edit { action="device", key=43, alias="", priority=1, limit=-1, fixedIp="192.0.2.3" };
                    try { again.Change(edit); throw new Exception("Duplicate reservation accepted"); }
                    catch (ArgumentException) { }
                    edit.key = 42;
                    edit.fixedIp = "";
                    again.Change(edit);
                    Expect(!again.Snapshot(false, "").Contains("192.0.2.3"), "Reservation not removed");
                }
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        static void CheckReadFailure()
        {
            string dir = Path.Combine(Path.GetTempPath(), "Harbor-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                using (var app = new Manager(dir))
                {
                    var hotspot = new Hotspot { On = true, Capacity = 8 };
                    hotspot.Peers.Add(new Peer { Key = 2, Name = "", Ip = "192.0.2.2" });
                    app.Sync(hotspot, "");
                    app.Tick();
                    System.Threading.Thread.Sleep(5);
                    hotspot.Peers.Add(new Peer { Key = 4, Name = "", Ip = "" });
                    app.Sync(hotspot, "");
                    app.Change(DeviceEdit(2, "", 1, 5000));
                    app.Change(new Edit { action = "slots", slots = 1, followCapacity = false, newDeviceLimit = 200 });
                    Lane lane = app.CurrentRules.Lanes[2];

                    System.Threading.Thread.Sleep(5);
                    app.Sync(null, "temporary failure");
                    var lanes = app.CurrentRules.Lanes;
                    Expect(lanes.ContainsKey(2) && ReferenceEquals(lanes[2], lane),
                        "Failed read cut off a limited device or dropped its queue");
                    Expect(lanes[4].Kbps == 0, "Failed read let a waiting device through");
                    Expect((bool)DeviceState(app, 2)["online"] && (string)DeviceState(app, 2)["ip"] == "192.0.2.2" &&
                        (string)PanelState(app)["issue"] == "temporary failure", "Failed read lost the known device or its warning");
                    app.CurrentRules.Observed.Touch(6);
                    app.Sync(null, "temporary failure");
                    Expect(app.CurrentRules.Lanes.ContainsKey(6) && DeviceNumber(app, 6, "limit") == 200,
                        "Device joining during failed reads stayed blocked");

                    hotspot.Peers.Reverse();
                    app.Sync(hotspot, "");
                    Expect(SeatKeys(PanelState(app), "granted").SequenceEqual(new long[] { 2 }),
                        "Failed read changed which device holds the seat");
                    app.Sync(new Hotspot { On = false }, "");
                    app.Sync(null, "temporary failure");
                    Expect(app.CurrentRules.Lanes.Count == 0 && !(bool)DeviceState(app, 2)["online"],
                        "Confirmed shutdown kept devices online");
                }
            }
            finally { Directory.Delete(dir, true); }
        }

        static void CheckDamagedRecords()
        {
            string dir = Path.Combine(Path.GetTempPath(), "Harbor-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, "devices.json");
            try
            {
                using (var app = new Manager(dir))
                {
                    var hotspot = new Hotspot { On = true, Capacity = 8 };
                    hotspot.Peers.Add(new Peer { Key = 2, Name = "", Ip = "" });
                    app.Sync(hotspot, "");
                    app.Change(DeviceEdit(2, "kept", 1, 0));
                }
                foreach (var damage in new[] { new byte[0], new byte[400], new byte[] { (byte)'{', (byte)'"' } })
                {
                    File.WriteAllBytes(file, damage);
                    // The second start proves that saving did not destroy the recovered records.
                    for (int start = 0; start < 2; start++)
                        using (var app = new Manager(dir))
                        {
                            Expect((string)DeviceState(app, 2)["alias"] == "kept" && DeviceNumber(app, 2, "limit") == 0,
                                "Damaged records were not restored from the backup");
                            Expect((app.LoadNotice != null) == (start == 0), "Recovery was not reported exactly once");
                        }
                }
                Expect(Directory.GetFiles(dir, "devices.json.bad-*").Length == 3, "Damaged records were not kept");

                using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    bool refused = false;
                    try { using (new Manager(dir)) { } }
                    catch (IOException) { refused = true; }
                    Expect(refused, "A locked file was treated as damaged records");
                }
                File.Delete(file);
                using (var app = new Manager(dir))
                    Expect((string)DeviceState(app, 2)["alias"] == "kept", "Missing records ignored the backup");

                File.WriteAllText(file, "{");
                File.WriteAllText(file + ".bak", "{");
                using (var app = new Manager(dir))
                    Expect(((System.Collections.ICollection)PanelState(app)["devices"]).Count == 0 && app.LoadNotice != null,
                        "Unrecoverable records prevented a fresh start");
            }
            finally { Directory.Delete(dir, true); }
        }

        static void CheckOversizedFrame()
        {
            var meter = new Meter();
            var lane = new Lane(meter, 200);
            int sent = 0;
            long bytes = 0;
            for (int ms = 0; ms <= 60000; ms += 10)
            {
                if (ms % 1000 == 0)
                    foreach (int size in new[] { 3000, 100 })
                        lane.Submit(Ticks(ms), true, size, () => { sent++; bytes += size; }, () => new byte[size]);
                lane.Release(Ticks(ms), (frame, length, down) => { sent++; bytes += length; });
            }
            Expect(sent > 2, "A frame larger than the burst blocked the queue");
            // 200 kbps for 60 s is 1,500,000 bytes, plus the burst and one frame of debt.
            for (int ms = 60000; ms <= 120000; ms += 10)
            {
                lane.Submit(Ticks(ms), true, 3000, () => bytes += 3000, () => new byte[3000]);
                lane.Release(Ticks(ms), (frame, length, down) => bytes += length);
            }
            Expect(bytes >= 1500000 && bytes <= 1690000 && meter.Down == bytes, "Oversized frames broke the rate limit");
        }

        static void CheckManyRecords()
        {
            string dir = Path.Combine(Path.GetTempPath(), "Harbor-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var json = new JavaScriptSerializer { MaxJsonLength = Int32.MaxValue };
                var old = new History { Devices = Enumerable.Range(1, 12000)
                    .Select(i => new Device { Key = 0x020000000000L + i, Name = "Phone", Ip = "192.0.2.20" }).ToList() };
                File.WriteAllText(Path.Combine(dir, "devices.json"), json.Serialize(old));
                using (var app = new Manager(dir))
                    Expect(app.Snapshot(false, "").Contains(Peer.Address(0x020000000000L + 12000)), "Snapshot lost records");
                Expect(json.Deserialize<History>(File.ReadAllText(Path.Combine(dir, "devices.json"))).Devices.Count == 12000,
                    "Saving many records lost some");
            }
            finally { Directory.Delete(dir, true); }
        }

        static void CheckPanelTask()
        {
            var task = new StartupTasks().Definition(false);
            Expect((int)task.Settings.Priority == 5, "The panel task runs below normal priority");
            Expect((string)task.Actions[1].Arguments == "--background", "The panel task opens a window at logon");
        }

        public static int Main()
        {
            try
            {
                CheckSeats();
                CheckSeatSettings();
                CheckSeatPreview();
                CheckNewDeviceLimit();
                CheckRuleUpdates();
                CheckPacing();
                CheckDhcp();
                CheckObservedClients();
                CheckAddressSaveAfterOffer();
                CheckDuplicateReservations();
                CheckReservationLeaseLifetime();
                CheckStorage();
                CheckReadFailure();
                CheckDamagedRecords();
                CheckOversizedFrame();
                CheckManyRecords();
                CheckPanelTask();
                Console.WriteLine("Seats, pacing, persistence and device identity passed");
                return 0;
            }
            catch (Exception ex) { Console.WriteLine(ex.Message); return 1; }
        }
    }
}
