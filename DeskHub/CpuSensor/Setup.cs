using System.Diagnostics;
using System.Security.Principal;
using System.ServiceProcess;
using DeskHub.Monitoring;
using DeskHub.Sensors;
using Microsoft.Win32;

internal static class Setup
{
    const string Id = SensorService.Id;
    static readonly string DirectoryPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "DeskHub");
    static readonly string Target = Path.Combine(DirectoryPath, "DeskHub.Service.exe");

    static void Control(params string[] args)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true
        };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        using var command = Process.Start(start)!;
        command.WaitForExit();
        if (command.ExitCode != 0) throw new System.ComponentModel.Win32Exception(command.ExitCode);
    }

    static void Stop()
    {
        using var service = new ServiceController(Id);
        if (service.Status != ServiceControllerStatus.Stopped)
        {
            if (service.Status != ServiceControllerStatus.StopPending) service.Stop(false);
            service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(12));
        }
    }

    static void Verify()
    {
        using var service = new ServiceController(Id);
        service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(12));
        var previous = default(CpuSnapshot);
        for (int i = 0; i < 16; i++)
        {
            var current = CpuSnapshot.Read();
            if (current is { Celsius: > 0, Watts: > 0 } && current.Time > previous.Time)
            {
                if (previous.Watts > 0) return;
                previous = current;
            }
            Thread.Sleep(850);
        }
        throw new InvalidDataException("CPU telemetry unavailable");
    }

    static void RetireLegacy(string sid)
    {
        string legacyExe = Path.Combine(DirectoryPath, "DeskHub.Thermals.exe");
        string taskName = "DeskHub CPU Temperature " + sid;
        dynamic scheduler = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
        scheduler.Connect();
        dynamic folder = scheduler.GetFolder("\\");
        dynamic? task = null;
        try { task = folder.GetTask(taskName); }
        catch (Exception e) when (e.HResult == unchecked((int)0x80070002)) { }
        if (task != null)
        {
            string actionPath = task.Definition.Actions.Count == 1
                ? ((string)task.Definition.Actions[1].Path).Trim().Trim('"')
                : "";
            if (string.Equals(actionPath, legacyExe, StringComparison.OrdinalIgnoreCase))
            {
                bool running = task.State == 4;
                task.Enabled = false;
                if (running) task.Stop(0);
                folder.DeleteTask(taskName, 0);
            }
        }
        if (File.Exists(legacyExe) && !File.GetAttributes(legacyExe).HasFlag(FileAttributes.ReparsePoint))
        {
            try { File.Delete(legacyExe); } catch { }
        }
    }

    public static int Change(string action, string sid)
    {
        using var user = WindowsIdentity.GetCurrent();
        if (user.User?.Value != sid || !new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator)) return 5;
        try
        {
            if (Directory.Exists(DirectoryPath) && File.GetAttributes(DirectoryPath).HasFlag(FileAttributes.ReparsePoint)) return 5;
            if (File.Exists(Target) && File.GetAttributes(Target).HasFlag(FileAttributes.ReparsePoint)) return 5;
            string command = $"\"{Target}\" --service {sid}";
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + Id);
            bool exists = key != null;
            if (exists && !string.Equals(key!.GetValue("ImagePath") as string, command, StringComparison.OrdinalIgnoreCase)) return 183;
            if (action == "--uninstall")
            {
                if (!exists) return 0;
                Stop();
                Control("delete", Id);
                File.Delete(Target);
                return 0;
            }
            if (!PawnCpu.Supported()) return 50;
            if (!File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PawnIO", "PawnIOLib.dll"))) return 126;
            Directory.CreateDirectory(DirectoryPath);
            string staging = Path.Combine(DirectoryPath, Guid.NewGuid() + ".tmp");
            string backup = staging + ".old";
            bool created = false, replaced = false;
            try
            {
                File.Copy(Environment.ProcessPath!, staging);
                if (exists) Stop();
                if (File.Exists(Target)) File.Replace(staging, Target, backup);
                else File.Move(staging, Target);
                replaced = true;
                if (!exists)
                {
                    Control("create", Id, "binPath=", command, "start=", "auto", "depend=", "PawnIO",
                        "DisplayName=", "DeskHub CPU Sensors");
                    created = true;
                    Control("description", Id, "DeskHub · 本机 CPU 温度与封装功耗采集（PawnIO）");
                    Control("failure", Id, "reset=", "86400", "actions=", "restart/10000/restart/60000");
                }
                Control("start", Id);
                Verify();
            }
            catch
            {
                if (created || (exists && replaced)) Stop();
                if (created) Control("delete", Id);
                if (File.Exists(backup)) File.Move(backup, Target, true);
                else if (replaced && !exists) File.Delete(Target);
                if (exists) Control("start", Id);
                throw;
            }
            finally { File.Delete(staging); }
            File.Delete(backup);
            try { RetireLegacy(sid); }
            catch { return 301; }
            return 0;
        }
        catch (Exception ex) { return ex.HResult; }
    }
}
