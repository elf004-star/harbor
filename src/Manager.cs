using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace Harbor
{
    internal sealed class Device
    {
        public long Key;
        public string Name = "", Alias = "", Ip = "", FixedIp = "";
        public int Priority = 1, Limit = -1;
        public long Arrival, LastSeen, Down, Up, TodayDown, TodayUp;
        [ScriptIgnore] public bool Online;
        [ScriptIgnore] public Meter Meter = new Meter();
        [ScriptIgnore] public double Rx, Tx;
        [ScriptIgnore] public Lane Lane;

        public void Sample(double seconds)
        {
            long down = Interlocked.Exchange(ref Meter.Down, 0);
            long up = Interlocked.Exchange(ref Meter.Up, 0);
            Down += down;
            Up += up;
            TodayDown += down;
            TodayUp += up;
            Rx = down / seconds;
            Tx = up / seconds;
        }
    }

    internal sealed class History
    {
        public int Slots;
        public string Day;
        public long Since;
        public List<Device> Devices = new List<Device>();
    }

    internal sealed class Edit
    {
        public string action { get; set; }
        public string alias { get; set; }
        public string fixedIp { get; set; }
        public long key { get; set; }
        public int? slots { get; set; }
        public bool? followCapacity { get; set; }
        public int? request { get; set; }
        public int? priority { get; set; }
        public int? limit { get; set; }
    }

    internal sealed class Manager : IDisposable
    {
        readonly string path;
        readonly History history;
        readonly JavaScriptSerializer json = new JavaScriptSerializer();
        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly ObservedClients observed = new ObservedClients();
        Hotspot hotspot;
        PacketFilter filter;
        LeaseBook leases = new LeaseBook();
        Rules rules;
        string problem = "", saveError = "";
        long lastSample, lastSave, retry;
        SeatAllocation seats;
        int slotRevision;
        int SlotCapacity { get { return hotspot != null && hotspot.On ? hotspot.Capacity : 0; } }
        internal Rules CurrentRules { get { return rules; } }
        public static long Now { get { return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); } }

        public Manager(string directory)
        {
            path = Path.Combine(directory, "devices.json");
            history = File.Exists(path) ? json.Deserialize<History>(File.ReadAllText(path)) : new History();
            if (history == null || history.Devices == null) throw new InvalidDataException("设备记录损坏");
            rules = new Rules(new Dictionary<long, Lane>(), null, observed);
            seats = SeatAllocation.Calculate(history.Devices, history.Slots, SlotCapacity);
        }

        public void Sync(Hotspot current, string error)
        {
            if (current != null && current.Pool != null && hotspot != null && hotspot.Pool != null &&
                (current.Pool.Gateway != hotspot.Pool.Gateway || current.Pool.Mask != hotspot.Pool.Mask))
                leases = new LeaseBook();
            hotspot = current;
            problem = error;
            long time = Now;
            var online = new HashSet<long>();
            if (current != null && current.On)
            {
                var peers = new List<Peer>(current.Peers);
                foreach (Peer peer in observed.Active(time, ObservedClients.Timeout))
                    if (!peers.Any(p => p.Key == peer.Key)) peers.Add(peer);
                foreach (Peer peer in peers)
                {
                    online.Add(peer.Key);
                    Device device = history.Devices.Find(d => d.Key == peer.Key);
                    if (device == null)
                    {
                        device = new Device { Key = peer.Key };
                        history.Devices.Add(device);
                    }
                    if (!device.Online && (device.Arrival == 0 || lastSample > 0 || time - device.LastSeen > 5000))
                        device.Arrival = time * 100 + online.Count;
                    device.Online = true;
                    device.LastSeen = time;
                    if (peer.Name != "") device.Name = peer.Name;
                    device.Ip = peer.Ip;
                    if (current.Pool != null)
                    {
                        // ICS can retain the old address until its lease expires.
                        // Prefer the address confirmed by local neighbour discovery.
                        uint granted = leases.Lookup(peer.Key, false);
                        uint configured = AddressPool.Parse(device.FixedIp);
                        if (current.Pool.Matches(configured, peer.Key)) device.Ip = device.FixedIp;
                        else if (current.Pool.Matches(granted, peer.Key)) device.Ip = AddressPool.Format(granted);
                        current.Pool.Observe(AddressPool.Parse(device.Ip), peer.Key);
                    }
                }
            }
            foreach (Device d in history.Devices)
                if (!online.Contains(d.Key)) d.Online = false;

            if (current != null && current.On && current.Adapter == null)
                problem = "无法确认热点网卡，请检查 Windows 移动热点的网络共享";
            UpdateRules();
            string id = current == null || current.Adapter == null ? null : current.Adapter.Id;
            if (filter != null && (filter.AdapterId != id || filter.Error != null))
            {
                if (filter.Error != null)
                {
                    problem = filter.Error;
                    retry = time + 5000;
                }
                filter.Dispose();
                filter = null;
                observed.Clear();
            }
            if (id != null && filter == null && time >= retry)
            {
                try { filter = new PacketFilter(id, rules); }
                catch (Exception ex) { problem = ex.Message; retry = time + 5000; }
            }
            if (id != null && filter == null && String.IsNullOrEmpty(problem))
                problem = "正在重试连接流量驱动";
        }

        void UpdateRules()
        {
            seats = SeatAllocation.Calculate(history.Devices, history.Slots, SlotCapacity);
            slotRevision++;
            var map = new Dictionary<long, Lane>();
            foreach (Device d in history.Devices)
            {
                if (!d.Online) { d.Lane = null; continue; }
                int kbps = seats.Granted.Contains(d.Key) ? d.Limit : 0;
                if (d.Lane == null || d.Lane.Kbps != kbps) d.Lane = new Lane(d.Meter, kbps);
                map.Add(d.Key, d.Lane);
            }
            var reservations = new Dictionary<long, uint>();
            if (hotspot != null && hotspot.On && hotspot.Pool != null)
            {
                foreach (Device d in history.Devices)
                {
                    uint ip = AddressPool.Parse(d.FixedIp);
                    if (hotspot.Pool.Usable(ip)) reservations.Add(d.Key, ip);
                }
            }
            var dhcp = reservations.Count == 0 ? null : new Dhcp(hotspot.Pool, leases, reservations, observed);
            rules = new Rules(map, dhcp, observed);
            if (filter != null) filter.Update(rules);
        }

        string AddressIssue(long key, string address)
        {
            if (String.IsNullOrEmpty(address)) return "";
            if (hotspot == null || !hotspot.On || hotspot.Pool == null) return "等待热点网络就绪";
            uint ip = AddressPool.Parse(address);
            if (ip == 0) return "请输入完整的 IPv4 地址";
            if (ip == hotspot.Pool.Gateway) return "该地址是热点网关";
            if (!hotspot.Pool.Usable(ip)) return "请选择热点网段内可用的主机地址";
            if (history.Devices.Any(d => d.Key != key && d.FixedIp == address)) return "该 IP 已为其他设备保留";
            if (hotspot.Pool.Busy(ip, key) || leases.Busy(ip, key)) return "该 IP 已被占用或发生冲突";
            return "";
        }

        int SlotSetting(Edit edit)
        {
            if (edit.followCapacity == true || (edit.followCapacity == null && edit.slots == SlotCapacity))
                return 0;
            return edit.slots ?? history.Slots;
        }

        public string PreviewSlots(Edit edit)
        {
            var preview = SeatAllocation.Calculate(history.Devices, SlotSetting(edit), SlotCapacity);
            return json.Serialize(new {
                type = "slotsPreview", request = edit.request, slotRevision = slotRevision,
                slots = preview.Effective, granted = preview.Granted, waiting = preview.Waiting
            });
        }

        public void Change(Edit edit)
        {
            if (edit.action == "slots")
            {
                int capacity = SlotCapacity;
                if (capacity == 0) throw new ArgumentException("等待热点容量就绪");
                if (edit.slots.HasValue && (edit.slots < 1 || edit.slots > capacity))
                    throw new ArgumentException("当前最多可设为 " + capacity + " 台，请重新选择上网名额");
                int previous = history.Slots;
                history.Slots = SlotSetting(edit);
                try { Save(); } catch { history.Slots = previous; throw; }
            }
            else if (edit.action == "device")
            {
                Device device = history.Devices.Find(d => d.Key == edit.key);
                if (device == null || edit.alias == null || edit.alias.Length > 32 ||
                    !edit.priority.HasValue || edit.priority < 0 || edit.priority > 2 ||
                    !edit.limit.HasValue || edit.limit < -1 || edit.limit > 10000000)
                    throw new ArgumentException("请检查设备备注、优先级和限速值");
                string alias = device.Alias, fixedIp = device.FixedIp;
                string proposed = (edit.fixedIp ?? fixedIp).Trim();
                if (proposed != fixedIp)
                {
                    string issue = AddressIssue(device.Key, proposed);
                    if (issue != "") throw new ArgumentException(issue);
                }
                device.FixedIp = proposed;
                int priority = device.Priority, limit = device.Limit;
                device.Alias = edit.alias.Trim();
                device.Limit = edit.limit.Value;
                device.Priority = edit.priority.Value;
                try { Save(); }
                catch
                {
                    device.Alias = alias;
                    device.FixedIp = fixedIp;
                    device.Priority = priority;
                    device.Limit = limit;
                    throw;
                }
            }
            else throw new ArgumentException("未知操作");
            UpdateRules();
        }

        public void Tick()
        {
            long now = clock.ElapsedMilliseconds;
            double seconds = Math.Max(0.001, (now - lastSample) / 1000.0);
            lastSample = now;
            string day = DateTime.Now.ToString("yyyy-MM-dd");
            foreach (var d in history.Devices)
            {
                if (history.Day != day) d.TodayDown = d.TodayUp = 0;
                d.Sample(seconds);
            }
            history.Day = day;
            if (history.Since == 0 && filter != null && filter.Running) history.Since = Now;
            if (now - lastSave >= 10000) TrySave();
        }

        void Save()
        {
            string temp = path + ".tmp";
            File.WriteAllText(temp, json.Serialize(history), new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
            saveError = "";
            lastSave = clock.ElapsedMilliseconds;
        }

        void TrySave()
        {
            try { Save(); }
            catch (Exception ex) { saveError = "保存失败 · " + ex.Message; }
        }

        public string Snapshot(bool sample, string message, int? slotSaveRequest = null)
        {
            bool on = hotspot != null && hotspot.On;
            bool live = on && filter != null && filter.Running && rules.Control == filter.Controlling;
            var devices = history.Devices.Select(d => new {
                key = d.Key, mac = Peer.Address(d.Key), name = d.Name, alias = d.Alias,
                ip = d.Ip, online = d.Online, last = d.LastSeen, arrival = d.Arrival,
                fixedIp = d.FixedIp, addressIssue = AddressIssue(d.Key, d.FixedIp),
                down = d.Down, up = d.Up, today = d.TodayDown + d.TodayUp,
                rx = d.Online && live ? d.Rx : 0, tx = d.Online && live ? d.Tx : 0,
                limit = d.Limit, priority = d.Priority,
                state = !d.Online ? "offline" : !live ? "pending" : d.Limit == 0 ? "paused"
                    : seats.Granted.Contains(d.Key) ? "active" : "waiting"
            }).ToArray();
            return json.Serialize(new {
                on = on, live = live, sample = sample, message = message,
                gateway = on && hotspot.Pool != null ? AddressPool.Format(hotspot.Pool.Gateway) : "",
                mask = on && hotspot.Pool != null ? AddressPool.Format(hotspot.Pool.Mask) : "",
                issue = !String.IsNullOrEmpty(problem) ? problem : saveError,
                ssid = on ? hotspot.Ssid : "", capacity = hotspot == null ? 0 : hotspot.Capacity,
                slots = seats.Effective, slotSetting = history.Slots, slotCapacity = SlotCapacity,
                slotRevision = slotRevision, slotSaveRequest = slotSaveRequest,
                granted = seats.Granted, waiting = seats.Waiting,
                devices = devices, since = history.Since, time = Now
            });
        }

        public void Dispose()
        {
            if (filter != null) filter.Dispose();
            Tick();
            TrySave();
        }
    }
}
