using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Windows.Foundation;
using Windows.Networking.Connectivity;
using Windows.Networking.NetworkOperators;

namespace Harbor
{
    internal static class HotspotWatchdog
    {
        static readonly string Upstream = Path.Combine(App.Data, "upstream.txt");

        static void Log(string message)
        {
            try
            {
                string path = Path.Combine(App.Data, "hotspot.log");
                if (File.Exists(path) && new FileInfo(path).Length >= 1024 * 1024)
                    File.WriteAllText(path, "");
                File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss  ") + message + Environment.NewLine);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        static Guid AdapterId(ConnectionProfile profile)
        {
            var adapter = profile.NetworkAdapter;
            return adapter == null ? Guid.Empty : adapter.NetworkAdapterId;
        }

        static void Switch(NetworkOperatorTetheringManager manager, bool on)
        {
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    var operation = on ? manager.StartTetheringAsync() : manager.StopTetheringAsync();
                    var elapsed = Stopwatch.StartNew();
                    while (operation.Status == AsyncStatus.Started)
                    {
                        if (elapsed.ElapsedMilliseconds >= 60000)
                        {
                            operation.Cancel();
                            throw new TimeoutException("热点操作超时");
                        }
                        Thread.Sleep(200);
                    }
                    var status = operation.GetResults().Status;
                    if (status == TetheringOperationStatus.Success) return;
                    throw new InvalidOperationException((on ? "开启" : "关闭") + "热点失败 · " + status);
                }
                catch (Exception)
                {
                    if (attempt == 3) throw;
                    Thread.Sleep(10000);
                }
            }
        }

        static void Remember(Guid id)
        {
            if (id != Guid.Empty) File.WriteAllText(Upstream, id.ToString());
        }

        static NetworkOperatorTetheringManager Rebind(NetworkOperatorTetheringManager manager,
                                                       ConnectionProfile profile, Guid id)
        {
            Log("上游网卡已改变，正在重新共享");
            Switch(manager, false);
            Thread.Sleep(5000);
            var current = NetworkOperatorTetheringManager.CreateFromConnectionProfile(profile);
            Switch(current, true);
            Remember(id);
            Log("已切换到当前上游网卡");
            return current;
        }

        // Wi-Fi may become the default route several minutes after a wired login.
        static void WatchUpstream(NetworkOperatorTetheringManager manager, Guid known)
        {
            if (known == Guid.Empty) return;
            int changes = 0;
            for (int i = 0; i < 20 && changes < 2; i++)
            {
                Thread.Sleep(15000);
                var profile = NetworkInformation.GetInternetConnectionProfile();
                if (profile == null) continue;
                Guid id = AdapterId(profile);
                if (id == Guid.Empty || id == known) continue;
                if (manager.TetheringOperationalState != TetheringOperationalState.On) return;
                manager = Rebind(manager, profile, id);
                known = id;
                changes++;
            }
        }

        public static int Run()
        {
            try
            {
                Directory.CreateDirectory(App.Data);
                var profile = NetworkInformation.GetInternetConnectionProfile();
                for (int i = 0; profile == null && i < 12; i++)
                {
                    Thread.Sleep(10000);
                    profile = NetworkInformation.GetInternetConnectionProfile();
                }
                if (profile == null) throw new InvalidOperationException("等待上游网络超时");
                var manager = NetworkOperatorTetheringManager.CreateFromConnectionProfile(profile);
                var state = manager.TetheringOperationalState;
                if (state == TetheringOperationalState.InTransition)
                {
                    Thread.Sleep(10000);
                    state = manager.TetheringOperationalState;
                    if (state == TetheringOperationalState.InTransition) return 0;
                }

                Guid id = AdapterId(profile);
                if (state == TetheringOperationalState.On)
                {
                    Guid previous;
                    if (!File.Exists(Upstream) || !Guid.TryParse(File.ReadAllText(Upstream), out previous))
                    {
                        Remember(id);
                        return 0;
                    }
                    if (id == Guid.Empty || previous == id) return 0;
                    manager = Rebind(manager, profile, id);
                }
                else
                {
                    Switch(manager, true);
                    Remember(id);
                    Log("已自动开启移动热点");
                }
                WatchUpstream(manager, id);
                return 0;
            }
            catch (Exception ex)
            {
                Log(ex.GetBaseException().Message);
                return 1;
            }
        }
    }
}
