using Microsoft.Win32.SafeHandles;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Harbor
{
    // Windows Packet Filter 3.6.2, x64, packed structures from include/Common.h.
    // The driver only sees the handle of the Wi-Fi Direct adapter selected by GUID.
    internal unsafe sealed class PacketFilter : IDisposable
    {
        const int ListAdapters = 1, SendDown = 2, SendUp = 3, SetMode = 5, Flush = 6,
            SetEvent = 7, GetMode = 13, ReadBatch = 22;
        const int Listen = 12, Tunnel = 3;
        const int Batch = 64, BufferSize = 9216;
        public const int Header = 52; // LIST_ENTRY, flags, length and NDIS metadata
        const int Direction = 16, Length = 20;
        readonly SafeFileHandle handle;
        readonly ManualResetEvent signal = new ManualResetEvent(false);
        readonly Thread worker;
        readonly long adapter;
        readonly byte[] buffers = new byte[Batch * BufferSize];
        volatile Rules pending;
        volatile bool stopping;
        volatile int mode;
        public volatile string Error;
        public string AdapterId { get; private set; }
        public bool Controlling { get { return mode == Tunnel; } }
        public bool Running { get { return mode != 0 && Error == null; } }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeFileHandle CreateFile(string path, uint access, uint share,
            IntPtr security, uint creation, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool DeviceIoControl(SafeFileHandle file, uint code, void* input,
            int inputSize, void* output, int outputSize, out int returned, IntPtr overlapped);

        bool Call(int op, void* data, int size, bool readBack)
        {
            int returned;
            uint code = 0x83000000u | ((uint)(0x830 + op) << 2);
            return DeviceIoControl(handle, code, data, size, readBack ? data : null,
                readBack ? size : 0, out returned, IntPtr.Zero);
        }

        static void Check(bool success, string message)
        {
            if (!success) throw new Win32Exception(Marshal.GetLastWin32Error(), message +
                "（Windows " + Marshal.GetLastWin32Error() + "）");
        }

        long FindAdapter(string id)
        {
            const int count = 32, names = 4, handles = names + count * 256;
            byte[] list = new byte[4 + count * (256 + 8 + 4 + 6 + 2)];
            fixed (byte* p = list)
            {
                Check(Call(ListAdapters, p, list.Length, true), "无法枚举网卡");
                for (int i = 0; i < Math.Min(count, *(int*)p); i++)
                {
                    string name = Encoding.ASCII.GetString(list, names + 256 * i, 256).Split('\0')[0];
                    if (name.Equals(@"\DEVICE\" + id, StringComparison.OrdinalIgnoreCase))
                        return *(long*)(p + handles + i * 8);
                }
            }
            throw new InvalidOperationException("驱动未绑定热点网卡");
        }

        public PacketFilter(string adapterId, Rules rules)
        {
            AdapterId = adapterId;
            pending = rules;
            handle = CreateFile(@"\\.\NDISRD", 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            try
            {
                Check(!handle.IsInvalid, "无法打开 Windows Packet Filter");
                adapter = FindAdapter(adapterId);
                if (ReadMode() != 0) throw new InvalidOperationException("热点网卡正在由其他程序管理");
                worker = new Thread(Run) { IsBackground = true, Name = "Hotspot traffic" };
                worker.Start();
            }
            catch
            {
                handle.Dispose();
                signal.Dispose();
                throw;
            }
        }

        public void Update(Rules rules)
        {
            pending = rules;
            signal.Set();
        }

        int ReadMode()
        {
            long* state = stackalloc long[2];
            state[0] = adapter;
            state[1] = 0;
            Check(Call(GetMode, state, 12, true), "无法读取热点网卡状态");
            return (int)state[1];
        }

        void ChangeMode(int next)
        {
            long* data = stackalloc long[2];
            data[0] = adapter;
            if (mode != 0)
            {
                data[1] = 0;
                Check(Call(SetMode, data, 12, false), "无法解除旧规则");
                mode = 0;
                Call(Flush, data, 8, false);
            }
            data[1] = signal.SafeWaitHandle.DangerousGetHandle().ToInt64();
            Check(Call(SetEvent, data, 16, false), "无法注册流量事件");
            data[1] = next;
            Check(Call(SetMode, data, 12, false), "无法启用热点计量");
            mode = next;
        }

        static bool IsDhcp(byte* frame, int length)
        {
            if (length < 42 || frame[23] != 17) return false;
            int udp = 14 + (frame[14] & 15) * 4;
            if (udp < 34 || length < udp + 8 || frame[udp] != 0 || frame[udp + 2] != 0) return false;
            return (frame[udp + 1] == 67 && frame[udp + 3] == 68) ||
                   (frame[udp + 1] == 68 && frame[udp + 3] == 67);
        }

        static bool Management(int type, byte* frame, int length)
        {
            if (type == 0x0806 || type == 0x888e) return true;
            return type == 0x86dd && length >= 55 && frame[20] == 58 &&
                frame[54] >= 133 && frame[54] <= 136;
        }

        void Reply(byte[] frame)
        {
            var buffer = new byte[BufferSize];
            fixed (byte* packet = buffer)
            {
                *(int*)(packet + Direction) = 1;
                *(int*)(packet + Length) = frame.Length;
                Marshal.Copy(frame, 0, (IntPtr)(packet + Header), frame.Length);
                Forward(packet, true);
            }
        }

        void Forward(byte* packet, bool down)
        {
            long* request = stackalloc long[2];
            request[0] = adapter;
            request[1] = (long)packet;
            Check(Call(down ? SendDown : SendUp, request, 16, false), "转发失败，已停止控制");
        }

        void ForwardNative(IntPtr packet, bool down)
        {
            Forward((byte*)packet, down);
        }

        static byte[] CopyPacket(IntPtr packet, int length)
        {
            byte[] copy = new byte[Header + length];
            Marshal.Copy(packet, copy, 0, copy.Length);
            return copy;
        }

        void SendQueued(byte[] packet, int length, bool down, IntPtr scratch)
        {
            Marshal.Copy(packet, 0, scratch, Header + length);
            Forward((byte*)scratch, down);
        }

        void Process(byte* packet, Rules rules)
        {
            int length = *(int*)(packet + Length);
            bool down = (*(int*)(packet + Direction) & 1) != 0;
            if (length < 14 || length > BufferSize - Header)
                throw new InvalidOperationException("驱动返回的帧长度异常");
            byte* frame = packet + Header;
            int type = frame[12] * 256 + frame[13];
            byte* mac = frame + (down ? 0 : 6);
            long key = 0;
            for (int i = 0; i < 6; i++) key = (key << 8) | mac[i];
            // Traffic still addressed to a disconnected client cannot confirm it is online.
            if (!down && rules.Observed != null) rules.Observed.Touch(key);
            // DHCP starts before a joining MAC appears in Windows' client list.
            if (type == 0x0800 && IsDhcp(frame, length))
            {
                if (rules.Reservations != null)
                {
                    var message = new byte[length];
                    Marshal.Copy((IntPtr)frame, message, 0, length);
                    // Finish sending the decision before a reservation can be saved.
                    lock (rules.Reservations.SyncRoot)
                    {
                        byte[] response;
                        if (rules.Reservations.Handle(message, down, out response))
                        {
                            if (response != null) Reply(response);
                        }
                        else Forward(packet, down);
                        return;
                    }
                }
                if (rules.Control) Forward(packet, down);
                return;
            }
            if (Management(type, frame, length))
            {
                if (rules.Control) Forward(packet, down);
                return;
            }
            Lane lane;
            if (!rules.Lanes.TryGetValue(key, out lane))
            {
                if (rules.Control && !rules.BlockUntilSync(key)) Forward(packet, down);
                return;
            }
            if (!rules.Control)
            {
                lane.Observe(down, length);
                return;
            }
            IntPtr native = (IntPtr)packet;
            lane.Submit(Stopwatch.GetTimestamp(), down, length,
                () => ForwardNative(native, down),
                () => CopyPacket(native, length));
        }

        int Release(Rules rules, IntPtr scratch)
        {
            int wait = 100;
            Action<byte[], int, bool> send = (frame, length, down) => SendQueued(frame, length, down, scratch);
            foreach (Lane lane in rules.Lanes.Values)
                wait = Math.Min(wait, lane.Release(Stopwatch.GetTimestamp(), send));
            return wait;
        }

        void Run()
        {
            long* data = stackalloc long[2];
            try
            {
                long* batch = stackalloc long[2 + Batch];
                batch[0] = adapter;
                long nextCheck = 0;
                fixed (byte* start = buffers)
                {
                    for (int i = 0; i < Batch; i++) batch[2 + i] = (long)(start + i * BufferSize);
                    while (!stopping)
                    {
                        signal.Reset();
                        Rules current = pending;
                        int target = current.Control ? Tunnel : Listen;
                        if (mode != target) ChangeMode(target);
                        long now = Stopwatch.GetTimestamp();
                        if (now >= nextCheck)
                        {
                            if (ReadMode() != target) throw new InvalidOperationException("热点网卡已重置，正在重新连接");
                            nextCheck = now + 2 * Stopwatch.Frequency;
                        }
                        batch[1] = Batch; // number requested, followed by zero successes
                        bool read = Call(ReadBatch, batch, 16 + Batch * 8, true);
                        int count = read ? (int)(batch[1] >> 32) : 0;
                        if (count < 0 || count > Batch) throw new InvalidOperationException("驱动批次异常");
                        for (int i = 0; i < count; i++) Process(start + i * BufferSize, current);
                        int wait = current.Control ? Release(current, (IntPtr)start) : 100;
                        if (count == 0) signal.WaitOne(wait);
                    }
                }
            }
            catch (Exception ex) { Error = ex.Message; }
            finally
            {
                data[0] = adapter;
                data[1] = 0;
                Call(SetMode, data, 12, false);
                Call(SetEvent, data, 16, false);
                Call(Flush, data, 8, false);
                mode = 0;
                handle.Dispose();
            }
        }

        public void Dispose()
        {
            stopping = true;
            signal.Set();
            worker.Join();
            signal.Dispose();
        }
    }
}
