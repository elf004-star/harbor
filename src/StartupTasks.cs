using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Windows.Forms;

namespace Harbor
{
    // The user's scheduled tasks are the source of truth for both switches.
    internal sealed class StartupTasks
    {
        public const string Watch = "--hotspot";
        public const string Background = "--background";
        public const string DisableLegacy = "--disable-legacy-hotspot";
        const string LegacyName = "MobileHotspotWatchdog";
        const int InteractiveToken = 3, CreateOrUpdate = 6;
        const int LogonTrigger = 9, TimeTrigger = 1, ExecAction = 0;
        readonly dynamic scheduler, root;
        readonly string sid = WindowsIdentity.GetCurrent().User.Value;
        readonly string panelName, hotspotName;

        public StartupTasks()
        {
            scheduler = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true));
            scheduler.Connect();
            root = scheduler.GetFolder(@"\");
            panelName = "Harbor.Panel." + sid;
            hotspotName = "Harbor.Hotspot." + sid;
        }

        dynamic Find(string name)
        {
            try { return root.GetTask(name); }
            catch (FileNotFoundException) { return null; }
        }

        dynamic LegacyTask()
        {
            dynamic task = Find(LegacyName);
            if (task == null || !task.Enabled) return null;
            dynamic definition = task.Definition;
            string user = definition.Principal.UserId;
            if (String.IsNullOrEmpty(user)) return null;
            if (user != sid)
            {
                try
                {
                    if (new NTAccount(user).Translate(typeof(SecurityIdentifier)).Value != sid) return null;
                }
                catch (IdentityNotMappedException) { return null; }
            }
            if (definition.Actions.Count != 1) return null;
            dynamic action = definition.Actions[1];
            string script = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                                         "hotspot", "hotspot.vbs");
            if (action.Type != ExecAction ||
                !String.Equals(Path.GetFileName((string)action.Path), "wscript.exe", StringComparison.OrdinalIgnoreCase) ||
                !String.Equals(((string)action.Arguments).Trim('"'), script, StringComparison.OrdinalIgnoreCase))
                return null;
            return task;
        }

        public object Read(int? request)
        {
            dynamic panel = Find(panelName), hotspot = Find(hotspotName);
            bool legacy = LegacyTask() != null;
            return new {
                type = "startup", request = request, legacy = legacy,
                autoPanel = panel != null && (bool)panel.Enabled,
                autoHotspot = legacy || (hotspot != null && (bool)hotspot.Enabled)
            };
        }

        internal dynamic Definition(bool hotspot)
        {
            dynamic task = scheduler.NewTask(0);
            task.Principal.UserId = sid;
            task.Principal.LogonType = InteractiveToken;
            task.Settings.DisallowStartIfOnBatteries = false;
            task.Settings.StopIfGoingOnBatteries = false;
            task.Settings.ExecutionTimeLimit = hotspot ? "PT10M" : "PT0S";
            task.Settings.MultipleInstances = 2; // IgnoreNew
            dynamic logon = task.Triggers.Create(LogonTrigger);
            logon.UserId = sid;
            if (hotspot)
            {
                logon.Delay = "PT1M";
                task.Settings.StartWhenAvailable = true;
                dynamic hourly = task.Triggers.Create(TimeTrigger);
                hourly.StartBoundary = DateTime.Today.ToString("s");
                hourly.Repetition.Interval = "PT1H";
            }
            // The default of 7 runs below normal and would slow the panel's packet forwarding.
            else task.Settings.Priority = 5;
            dynamic action = task.Actions.Create(ExecAction);
            action.Path = Application.ExecutablePath;
            action.Arguments = hotspot ? Watch : Background;
            return task;
        }

        void Set(string name, bool enabled, Stack<Action> undo)
        {
            dynamic previous = Find(name);
            if (!enabled && previous == null) return;
            string xml = previous == null ? null : previous.Xml;
            if (enabled)
                root.RegisterTaskDefinition(name, Definition(name == hotspotName), CreateOrUpdate,
                                            sid, null, InteractiveToken, null);
            else
                root.DeleteTask(name, 0);
            undo.Push(() => {
                if (xml == null) root.DeleteTask(name, 0);
                else root.RegisterTask(name, xml, CreateOrUpdate, sid, null, InteractiveToken, null);
            });
        }

        public void Apply(Edit edit)
        {
            var undo = new Stack<Action>();
            try
            {
                if (edit.autoPanel.HasValue) Set(panelName, edit.autoPanel.Value, undo);
                if (edit.autoHotspot.HasValue)
                {
                    Set(hotspotName, edit.autoHotspot.Value, undo);
                    if (LegacyTask() != null) RetireLegacy();
                }
            }
            catch
            {
                while (undo.Count > 0) undo.Pop()();
                throw;
            }
        }

        // Only the old, highest-privilege task needs elevation. Recheck its owner and
        // command in the elevated process before disabling it. Keep the scripts intact.
        public void DisableLegacyTask()
        {
            dynamic legacy = LegacyTask();
            if (legacy != null) legacy.Enabled = false;
        }

        void RetireLegacy()
        {
            var start = new ProcessStartInfo(Application.ExecutablePath, DisableLegacy) {
                UseShellExecute = true, Verb = "runas"
            };
            using (var helper = Process.Start(start))
            {
                helper.WaitForExit();
                if (helper.ExitCode != 0 || LegacyTask() != null)
                    throw new InvalidOperationException("未能停用旧热点任务，请使用当前账户的管理员权限重试");
            }
        }
    }
}
