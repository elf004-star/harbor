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
        public int NewDeviceLimit = -1;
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
        public int? newDeviceLimit { get; set; }
        public bool? followCapacity { get; set; }
        public bool? autoHotspot { get; set; }
        public bool? autoPanel { get; set; }
        public int? request { get; set; }
        public int? priority { get; set; }
        public int? limit { get; set; }
    }

    internal sealed class Manager : IDisposable
    {
        readonly string path;
        readonly History history;
        readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = Int32.MaxValue };
        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly ObservedClients observed = new ObservedClients();
        HashSet<long> windowsPeers = new HashSet<long>();
        Hotspot hotspot;
        PacketFilter filter;
        readonly FixedAddresses addresses;
        readonly Dhcp dhcp;
        string sessionAdapter;
        AddressPool sessionPool;
        Rules rules;
        string problem = "", saveError = "";
        long lastSample, lastSave, retry;
        SeatAllocation seats;
        int slotRevision;
        int SlotCapacity { get { return hotspot != null && hotspot.On ? hotspot.Capacity : 0; } }
        internal Rules CurrentRules { get { return rules; } }
        public string LoadNotice { get; private set; }
        public string HotspotAdapterId { get { return sessionAdapter; } }
        public static long Now { get { return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); } }

        public Manager(string directory, Func<long> leaseClock = null)
        {
            path = Path.Combine(directory, "devices.json");
            history = Load();
            addresses = new FixedAddresses(new LeaseBook(leaseClock));
            dhcp = new Dhcp(addresses, observed);
            foreach (Device d in history.Devices) addresses.Reserve(d.Key, d.FixedIp);
            UpdateRules();
        }

        public void Sync(Hotspot current, string error)
        {
            problem = error;
            long time = Now;
            string id = current != null && current.On && current.Adapter != null ? current.Adapter.Id : null;
            string filterId = current != null && !current.On ? null : id ?? sessionAdapter;
            if (filter != null && (filter.AdapterId != filterId || filter.Error != null))
            {
                if (filter.Error != null)
                {
                    problem = filter.Error;
                    retry = time + 5000;
                }
                filter.Dispose();
                filter = null;
            }
            lock (addresses)
            {
                UpdateAddressSession(current, id);
                UpdatePeers(current != null, time);
                UpdateRules();
            }
            if (current != null && current.On && id == null)
                problem = "无法确认热点网卡，请检查 Windows 移动热点的网络共享";
            if (filterId != null && filter == null && time >= retry)
            {
                try { filter = new PacketFilter(filterId, rules); }
                catch (Exception ex) { problem = ex.Message; retry = time + 5000; }
            }
            if (id != null && filter == null && String.IsNullOrEmpty(problem))
                problem = "正在重试连接流量驱动";
        }

        void UpdateAddressSession(Hotspot current, string id)
        {
            var pool = current != null && current.On ? current.Pool : null;
            if ((current != null && !current.On) || (id != null && sessionAdapter != null && id != sessionAdapter) ||
                (pool != null && sessionPool != null &&
                    (pool.Network != sessionPool.Network || pool.Mask != sessionPool.Mask)))
            {
                addresses.Leases.Clear();
                dhcp.ClearRenewals();
                observed.Clear();
                windowsPeers.Clear();
                sessionAdapter = null;
                sessionPool = null;
            }
            if (id != null) sessionAdapter = id;
            if (pool != null) sessionPool = pool;
            // A failed read says nothing about the clients, so keep the last known state.
            hotspot = current ?? hotspot;
            addresses.Pool = sessionPool;
            addresses.Ready = pool != null && pool.NeighborsReady;
        }

        void UpdatePeers(bool fresh, long time)
        {
            var online = new HashSet<long>();
            if (hotspot != null && hotspot.On)
            {
                var listed = new HashSet<long>(hotspot.Peers.Select(p => p.Key));
                long snapshotTime = hotspot.PeerSnapshotTime == 0 ? time : hotspot.PeerSnapshotTime;
                foreach (long key in windowsPeers.Except(listed))
                    observed.ForgetThrough(key, snapshotTime);
                windowsPeers = listed;
                var peers = new List<Peer>(hotspot.Peers);
                foreach (Peer peer in observed.Active(time, ObservedClients.Timeout))
                    if (!listed.Contains(peer.Key)) peers.Add(peer);
                foreach (Peer peer in peers)
                {
                    online.Add(peer.Key);
                    Device device = history.Devices.Find(d => d.Key == peer.Key);
                    if (device == null)
                    {
                        device = new Device { Key = peer.Key, Limit = history.NewDeviceLimit };
                        history.Devices.Add(device);
                    }
                    if (!fresh && device.Online) continue;
                    if (!device.Online && (device.Arrival == 0 || lastSample > 0 || time - device.LastSeen > 5000))
                        device.Arrival = time * 100 + online.Count;
                    device.Online = true;
                    device.LastSeen = time;
                    if (peer.Name != "") device.Name = peer.Name;
                    device.Ip = peer.Ip;
                    if (addresses.Ready)
                    {
                        // ICS can retain the old address until its lease expires.
                        // Prefer the address confirmed by local neighbour discovery.
                        uint configured = AddressPool.Parse(device.FixedIp);
                        if (hotspot.Pool.Matches(configured, peer.Key)) device.Ip = device.FixedIp;
                        else
                        {
                            uint[] confirmed = addresses.Confirmed(device.Key, true);
                            if (confirmed.Length == 1) device.Ip = AddressPool.Format(confirmed[0]);
                        }
                    }
                }
            }
            foreach (Device d in history.Devices)
                if (!online.Contains(d.Key)) d.Online = false;
        }

        void UpdateRules()
        {
            seats = SeatAllocation.Calculate(history.Devices, history.Slots, SlotCapacity);
            slotRevision++;
            var map = new Dictionary<long, Lane>();
            var offlineLimits = new Dictionary<long, int>();
            foreach (Device d in history.Devices)
            {
                if (!d.Online)
                {
                    d.Lane = null;
                    offlineLimits[d.Key] = d.Limit;
                    continue;
                }
                int kbps = seats.Granted.Contains(d.Key) ? d.Limit : 0;
                if (d.Lane == null || d.Lane.Kbps != kbps) d.Lane = new Lane(d.Meter, kbps);
                map.Add(d.Key, d.Lane);
            }
            // Track Windows Offers even before the first reservation is saved.
            rules = new Rules(map, addresses.Pool == null ? null : dhcp, observed, history.NewDeviceLimit, offlineLimits);
            if (filter != null) filter.Update(rules);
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

        public string PreviewFixedIp(Edit edit)
        {
            string value = (edit.fixedIp ?? "").Trim();
            AddressIssue issue;
            lock (addresses) issue = addresses.Check(edit.key, value);
            return json.Serialize(new {
                type = "fixedIpPreview", request = edit.request, key = edit.key, address = value,
                reason = issue.ToString(), state = FixedAddresses.BlockingState(issue), issue = FixedAddresses.Explain(issue)
            });
        }

        static bool ValidLimit(int? limit)
        {
            return limit >= -1 && limit <= 10000000;
        }

        public void Change(Edit edit, Action saveStartup = null)
        {
            if (edit.action == "slots")
            {
                bool startupChanged = edit.autoHotspot.HasValue || edit.autoPanel.HasValue;
                if (startupChanged && saveStartup == null) throw new InvalidOperationException("无法保存登录设置");
                bool quotaChanged = edit.slots.HasValue || edit.followCapacity.HasValue;
                if (!quotaChanged && !edit.newDeviceLimit.HasValue)
                {
                    if (startupChanged) saveStartup();
                    return;
                }
                int capacity = SlotCapacity;
                if (quotaChanged && capacity == 0) throw new ArgumentException("等待热点容量就绪");
                if (edit.slots.HasValue && (edit.slots < 1 || edit.slots > capacity))
                    throw new ArgumentException("当前最多可设为 " + capacity + " 台，请重新选择上网名额");
                if (edit.newDeviceLimit.HasValue && !ValidLimit(edit.newDeviceLimit))
                    throw new ArgumentException("请检查陌生设备的速度上限");
                int previousSlots = history.Slots, previousLimit = history.NewDeviceLimit;
                if (quotaChanged) history.Slots = SlotSetting(edit);
                if (edit.newDeviceLimit.HasValue) history.NewDeviceLimit = edit.newDeviceLimit.Value;
                bool saved = false;
                try
                {
                    Save();
                    saved = true;
                    if (startupChanged) saveStartup();
                }
                catch
                {
                    history.Slots = previousSlots;
                    history.NewDeviceLimit = previousLimit;
                    if (saved) Save();
                    throw;
                }
            }
            else if (edit.action == "device")
            {
                Device device = history.Devices.Find(d => d.Key == edit.key);
                if (device == null || edit.alias == null || edit.alias.Length > 32 ||
                    !edit.priority.HasValue || edit.priority < 0 || edit.priority > 2 ||
                    !ValidLimit(edit.limit))
                    throw new ArgumentException("请检查设备备注、优先级和限速值");
                lock (addresses) SaveDevice(device, edit);
            }
            else throw new ArgumentException("未知操作");
            UpdateRules();
        }

        void SaveDevice(Device device, Edit edit)
        {
            string alias = device.Alias, fixedIp = device.FixedIp;
            string proposed = (edit.fixedIp ?? fixedIp ?? "").Trim();
            if (proposed != (fixedIp ?? ""))
            {
                var issue = addresses.Check(device.Key, proposed);
                if (issue != AddressIssue.None) throw new ArgumentException(FixedAddresses.Explain(issue));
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
            addresses.Reserve(device.Key, proposed);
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

        // Only unreadable content falls back. An I/O error must not look like lost records.
        History Load()
        {
            string backup = path + ".bak";
            History loaded;
            if (!File.Exists(path))
            {
                if (!File.Exists(backup)) return new History();
            }
            else
            {
                if (TryParse(File.ReadAllText(path), out loaded)) return loaded;
                // Moving the damaged file also stops the next save from replacing the good backup with it.
                string damaged = path + ".bad-" + DateTime.Now.ToString("yyyyMMdd-HHmmssfff");
                File.Move(path, damaged);
                LoadNotice = "设备记录已损坏，原文件保留为 " + damaged + "。\n";
            }
            bool restored = File.Exists(backup);
            if (!restored || !TryParse(File.ReadAllText(backup), out loaded))
            {
                restored = false;
                loaded = new History();
            }
            LoadNotice += restored ? "已从备份恢复设备记录和规则。" : "没有可用的备份，请重新设置设备规则。";
            return loaded;
        }

        bool TryParse(string text, out History result)
        {
            try { result = json.Deserialize<History>(text); }
            catch (Exception) { result = null; }
            return result != null && result.Devices != null && !result.Devices.Contains(null);
        }

        void Save()
        {
            string temp = path + ".tmp";
            byte[] content = new UTF8Encoding(false).GetBytes(json.Serialize(history));
            using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write))
            {
                file.Write(content, 0, content.Length);
                file.Flush(true);
            }
            if (File.Exists(path)) File.Replace(temp, path, path + ".bak");
            else File.Move(temp, path);
            saveError = "";
            lastSave = clock.ElapsedMilliseconds;
        }

        void TrySave()
        {
            try { Save(); }
            catch (Exception ex) { saveError = "保存失败 · " + ex.Message; }
        }

        public string Snapshot(bool sample, string message, int? slotSaveRequest = null, int? deviceSaveRequest = null)
        {
            bool on = hotspot != null && hotspot.On;
            bool live = on && filter != null && filter.Running && rules.Control == filter.Controlling;
            object[] devices;
            lock (addresses)
            {
                devices = history.Devices.Select(d => {
                    var issue = addresses.Check(d.Key, d.FixedIp);
                    var confirmed = addresses.Confirmed(d.Key, d.Online);
                    return new {
                        key = d.Key, mac = Peer.Address(d.Key), name = d.Name, alias = d.Alias,
                        ip = d.Ip, online = d.Online, last = d.LastSeen, arrival = d.Arrival,
                        fixedIp = d.FixedIp, addressIssue = FixedAddresses.Explain(issue), addressReason = issue.ToString(),
                        fixedIpState = addresses.Status(d, confirmed, issue),
                        currentIp = confirmed.Length == 1 ? AddressPool.Format(confirmed[0]) : "",
                        down = d.Down, up = d.Up, today = d.TodayDown + d.TodayUp,
                        rx = d.Online && live ? d.Rx : 0, tx = d.Online && live ? d.Tx : 0,
                        limit = d.Limit, priority = d.Priority,
                        state = !d.Online ? "offline" : !live ? "pending" : d.Limit == 0 ? "paused"
                            : seats.Granted.Contains(d.Key) ? "active" : "waiting"
                    };
                }).ToArray();
            }
            return json.Serialize(new {
                on = on, live = live, sample = sample, message = message,
                gateway = on && hotspot.Pool != null ? AddressPool.Format(hotspot.Pool.Gateway) : "",
                mask = on && hotspot.Pool != null ? AddressPool.Format(hotspot.Pool.Mask) : "",
                issue = !String.IsNullOrEmpty(problem) ? problem : saveError,
                ssid = on ? hotspot.Ssid : "", capacity = hotspot == null ? 0 : hotspot.Capacity,
                clientCount = on ? hotspot.ClientCount : null,
                slots = seats.Effective, slotSetting = history.Slots, slotCapacity = SlotCapacity,
                newDeviceLimit = history.NewDeviceLimit,
                slotRevision = slotRevision, slotSaveRequest = slotSaveRequest, deviceSaveRequest = deviceSaveRequest,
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
