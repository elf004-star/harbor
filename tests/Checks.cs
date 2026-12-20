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
            Expect(Seats.Select(all, 2).SetEquals(new long[] {1,2}), "Offline client took a seat");
            high.Online = true;
            Expect(Seats.Select(all, 2).SetEquals(new long[] {2,3}), "High priority did not preempt");
            high.Limit = 0;
            Expect(Seats.Select(all, 2).SetEquals(new long[] {1,2}), "Zero must release a seat");
            high.Limit = -1;
            high.Online = false;
            Expect(Seats.Select(all, 2).Contains(1), "Waiting client did not resume");
            low.Priority = 1;
            Expect(Seats.Select(all, 1).Single() == 1, "Equal priorities must preserve arrival order");
        }

        static void CheckPacing()
        {
            var zero = new Lane(new Meter(), 0);
            Expect(!zero.Admit(64, 0) && !zero.HasSpace(64), "Paused traffic was accepted");
            var free = new Lane(new Meter(), -1);
            Expect(free.Admit(1514, 0), "Unrestricted traffic was blocked");
            var lane = new Lane(new Meter(), 1000);
            long sent = 0;
            for (int ms = 0; ms < 10000; ms++)
            {
                long time = ms * Stopwatch.Frequency / 1000;
                if (lane.Admit(1250, time)) sent += 1250;
                else if (lane.HasSpace(1250)) lane.Enqueue(new byte[PacketFilter.Header + 1250]);
                while (lane.WaitMilliseconds(time) == 0) sent += lane.Take().Length - PacketFilter.Header;
            }
            Expect(sent >= 1248750 && sent <= 1252500, "Rate outside 1 Mbps plus initial burst");
            Console.WriteLine("Simulated 1 Mbps / 10 s: {0} bytes", sent);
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
                    foreach (var invalid in new[] {"192.0.2.0","192.0.2.1","192.0.2.255","192.0.2.77","192.0.3.8","192.0.2.01","junk"})
                    {
                        edit.fixedIp = invalid;
                        try { app.Change(edit); throw new Exception("Invalid IP accepted: " + invalid); }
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
                File.Delete(Path.Combine(dir, "devices.json"));
                File.Delete(Path.Combine(dir, "devices.json.tmp"));
                Directory.Delete(dir);
            }
        }

        public static int Main()
        {
            try
            {
                CheckSeats();
                CheckPacing();
                CheckDhcp();
                CheckStorage();
                Console.WriteLine("Seats, pacing, persistence and device identity passed");
                return 0;
            }
            catch (Exception ex) { Console.WriteLine(ex.Message); return 1; }
        }
    }
}
