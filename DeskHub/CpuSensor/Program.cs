using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using DeskHub.Monitoring;
using DeskHub.Sensors;

if (args is ["--service", string owner] && WindowsIdentity.GetCurrent().IsSystem)
{
    using var service = new SensorService(new SecurityIdentifier(owner));
    ServiceBase.Run(service);
    return 0;
}
if (args is ["--probe"]) return PawnCpu.Supported() ? 0 : 50;
if (args is [string action, string sid] && action is "--install" or "--uninstall")
    return Setup.Change(action, sid);
return 87;

internal sealed class SensorService : ServiceBase
{
    internal const string Id = "DeskHub.Sensors";
    readonly CancellationTokenSource stop = new();
    readonly PipeSecurity access = new();
    Task? worker;

    internal SensorService(SecurityIdentifier owner)
    {
        ServiceName = Id;
        CanShutdown = true;
        access.SetAccessRuleProtection(true, false);
        access.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        access.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        access.AddAccessRule(new PipeAccessRule(owner, PipeAccessRights.Read, AccessControlType.Allow));
    }

    protected override void OnStart(string[] args) => worker = Task.Run(() => Serve(stop.Token));
    protected override void OnShutdown() => OnStop();
    protected override void OnStop()
    {
        stop.Cancel();
        worker?.Wait(5000);
    }

    async Task Serve(CancellationToken token)
    {
        PawnCpu? cpu = null;
        CpuSnapshot cached = default;
        long retryAt = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using var pipe = NamedPipeServerStreamAcl.Create(CpuSnapshot.PipeName, PipeDirection.Out,
                        1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance,
                        0, 4096, access);
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
                    if (cpu != null) idle.CancelAfter(TimeSpan.FromSeconds(65));
                    try { await pipe.WaitForConnectionAsync(idle.Token); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        cpu?.Dispose();
                        cpu = null;
                        cached = default;
                        continue;
                    }
                    long now = Environment.TickCount64;
                    if (cpu == null && now >= retryAt)
                    {
                        retryAt = now + 10000;
                        cpu = new PawnCpu();
                    }
                    if (cpu != null && (cached.Time == 0 || now - cached.Time >= 500))
                    {
                        cached = cpu.Sample();
                        if (cpu.Failed)
                        {
                            cpu.Dispose();
                            cpu = null;
                            retryAt = now + 5000;
                        }
                    }
                    await pipe.WriteAsync(cached.Encode(), token);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    await Task.Delay(100, token);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    cpu?.Dispose();
                    cpu = null;
                    cached = default;
                    retryAt = Environment.TickCount64 + 10000;
                    await Task.Delay(500, token);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { cpu?.Dispose(); }
    }
}
