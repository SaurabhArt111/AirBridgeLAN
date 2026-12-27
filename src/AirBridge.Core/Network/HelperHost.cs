using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace AirBridge.Core.Network;

/// <summary>Windows plumbing of the elevated helper: who may connect, and to whom.</summary>
public static class HelperHost
{
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, char[] name, ref uint size);
    [DllImport("kernel32.dll")] private static extern bool SetProcessShutdownParameters(uint level, uint flags);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    /// <summary>Entry point of "AirBridge.exe --helper ...". Exit codes are only for troubleshooting.</summary>
    public static async Task<int> RunAsync(string pipeName, int appPid, Func<IAuditSink, RecoveryStore, INetworkState> net, Func<bool, Task<string>> menu)
    {
        using (var me = WindowsIdentity.GetCurrent())
            if (!new WindowsPrincipal(me).IsInRole(WindowsBuiltInRole.Administrator)) return 5;

        // Serve only the very program we belong to, and only the Windows user it runs as.
        SecurityIdentifier? user = Inspect(appPid, out string image);
        if (user == null || !string.Equals(image, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)) return 6;

        SetProcessShutdownParameters(0x100, 0);              // at log-off, end after the app, so its "restore" request still gets through
        using var app = Process.GetProcessById(appPid);
        using var exited = new CancellationTokenSource();
        _ = app.WaitForExitAsync().ContinueWith(_ => { try { exited.Cancel(); } catch (ObjectDisposedException) { } }, TaskScheduler.Default);

        var acl = new PipeSecurity();
        acl.SetSecurityDescriptorSddlForm("D:P(D;;FA;;;NU)(A;;FA;;;BA)(A;;FA;;;SY)");              // NU: never over the network
        acl.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
        await using var pipe = NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 65536, 65536, acl);

        using (var wait = CancellationTokenSource.CreateLinkedTokenSource(exited.Token))
        {
            wait.CancelAfter(TimeSpan.FromSeconds(30));
            try { await pipe.WaitForConnectionAsync(wait.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return 7; }
        }
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint client) || client != (uint)appPid) return 8;

        await new HelperServer(pipe, net, menu).RunAsync(exited.Token).ConfigureAwait(false);
        return 0;
    }

    private static SecurityIdentifier? Inspect(int pid, out string image)
    {
        image = "";
        IntPtr process = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
        if (process == IntPtr.Zero) return null;
        try
        {
            var name = new char[1024]; uint size = (uint)name.Length;
            if (QueryFullProcessImageNameW(process, 0, name, ref size)) image = new string(name, 0, (int)size);
            if (!OpenProcessToken(process, 8 /* TOKEN_QUERY */, out IntPtr token)) return null;
            try { using var id = new WindowsIdentity(token); return id.User; }
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(process); }
    }

    // ------------------------------------------------------------------------------------ app side

    /// <summary>Shows the UAC prompt, starts the helper and connects to it.</summary>
    public static async Task<Stream> StartAsync(CancellationToken ct)
    {
        string exe = Environment.ProcessPath ?? throw new NetworkStateException("AirBridge.exe was not found.");
        string name = "AirBridge." + Guid.NewGuid().ToString("N");
        Process? helper;
        try
        {
            // The UAC prompt blocks this call until the person answers.
            helper = await Task.Run(() => Process.Start(new ProcessStartInfo(exe, $"{HelperServer.Arg} {name} {Environment.ProcessId}") { UseShellExecute = true, Verb = "runas" }), ct).ConfigureAwait(false);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            throw new NetworkStateException("Windows asked for permission to change the network settings and got no. Nothing was changed.");
        }
        if (helper == null) throw new NetworkStateException("The AirBridge helper did not start.");
        int pid = helper.Id;

        var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous);
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(25));
            await pipe.ConnectAsync(limit.Token).ConfigureAwait(false);
            // The name is random and used once, but make sure anyway that it is our helper that answered.
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint server) || server != (uint)pid) throw new NetworkStateException("Another program answered instead of the AirBridge helper.");
            return pipe;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw new NetworkStateException("The AirBridge helper did not answer. Try again.");
        }
        catch { await pipe.DisposeAsync().ConfigureAwait(false); throw; }
        finally { helper.Dispose(); }
    }
}
