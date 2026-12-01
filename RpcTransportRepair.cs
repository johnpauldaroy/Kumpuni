using System.Net;
using System.Runtime.InteropServices;

namespace Kumpuni;

internal static class RpcTransportRepair
{
    internal const string ValueName = "RpcUseNamedPipeProtocol";
    private const int Managed = 1260;
    private const int Busy = 170;
    private const int SettingChanged = 1237;
    private const int RestartFailed = 1066;

    internal static async Task<ActionResult> ConfirmAsync(Target target, Form? owner)
    {
        DialogResult choice = MessageBox.Show(owner,
            $"{target.Path}\n\nRestore the Windows TCP default for outgoing print RPC on this PC? "
            + "This affects all shared printers on this PC and restarts its Print Spooler after checking for jobs. "
            + "Continue only if the Named pipes setting was a local troubleshooting change. Windows asks for administrator approval.",
            MainForm.ActionLabel(Repair.RestoreTcpPrintRpc), MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
        return choice == DialogResult.OK
            ? await Worker.RunElevatedRepairAsync(target, Repair.RestoreTcpPrintRpc)
            : new("The print RPC change was cancelled.", Code: 1223);
    }

    // The network worker checks elevation and holds the print repair lock.
    internal static int Apply(Target target)
    {
        if (SharingSettings.IsLocalHost(target) || IPAddress.TryParse(target.Host, out IPAddress? address) && IPAddress.IsLoopback(address)
            || Machine.Read() is not { Workstation: true, Build: >= 22621 })
            return 87;
        if (IsManaged() != false)
            return Managed;
        (string? output, int error) = PowerShellJson.RunAsync(ResetScript, TimeSpan.FromSeconds(45)).GetAwaiter().GetResult();
        return error != 0 ? error : output?.Trim() == "\"ok\"" ? 0 : 13;
    }

    internal static ActionResult DescribeResult(int code) => code switch
    {
        0 => new("Windows removed the Named pipes override and restarted the Print Spooler. Kumpuni checks the queue again.", Verified: true),
        Managed => new("Windows reports device management or could not confirm its management state. Ask the client administrator to review the print RPC policy.", Code: code),
        Busy => new("Windows reports pending print jobs, a busy Spooler, or another print repair. Finish the work and try again.", Code: code),
        SettingChanged => new("The outgoing RPC setting changed or was reapplied. Diagnose the current setting before retrying.", Code: code),
        RestartFailed => new("Windows could not restart the Print Spooler. Kumpuni attempted to restore the previous RPC setting. Diagnose before retrying.", Code: code),
        _ => new("Windows did not verify the TCP repair. Check the current print RPC setting and Spooler state before retrying.", Code: code)
    };

    internal static bool? IsManaged()
    {
        try
        {
            int result = NetGetJoinInformation(null, out IntPtr joinName, out int joinType);
            if (joinName != IntPtr.Zero)
                NetApiBufferFree(joinName);
            if (result != 0 || joinType is not (2 or 3))
                return null;
            if (joinType == 3)
                return true;

            result = NetGetAadJoinInformation(null, out IntPtr joinInfo);
            try
            {
                if (result != 0)
                    return null;
                if (joinInfo != IntPtr.Zero && Marshal.ReadInt32(joinInfo) == 1) // DSREG_DEVICE_JOIN
                    return true;
            }
            finally
            {
                if (joinInfo != IntPtr.Zero)
                    NetFreeAadJoinInformation(joinInfo);
            }

            result = IsDeviceRegisteredWithManagement(out bool enrolled, 0, IntPtr.Zero);
            return result == 0 ? enrolled : null;
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    private static readonly string ResetScript = $$"""
        $ErrorActionPreference = 'Stop'
        $name = '{{ValueName}}'
        $key = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey('SOFTWARE\Policies\Microsoft\Windows NT\Printers\RPC', $true)
        if ($null -eq $key) { exit {{SettingChanged}} }
        try {
            if ((Get-Service -Name Spooler).Status -ne 'Running' -or
                @(Get-CimInstance -ClassName Win32_PrintJob | Select-Object -First 1).Count -gt 0) { exit {{Busy}} }
            if ($key.GetValue($name) -ne 1 -or $key.GetValueKind($name) -ne 'DWord') { exit {{SettingChanged}} }
            $key.DeleteValue($name)
            try {
                Restart-Service -Name Spooler
                if ((Get-Service -Name Spooler).Status -ne 'Running') { throw 'Spooler did not restart' }
            } catch {
                if ($null -eq $key.GetValue($name)) { $key.SetValue($name, 1, [Microsoft.Win32.RegistryValueKind]::DWord) }
                if ((Get-Service -Name Spooler).Status -eq 'Stopped') { Start-Service -Name Spooler -ErrorAction SilentlyContinue }
                exit {{RestartFailed}}
            }
            if ($null -ne $key.GetValue($name)) { exit {{SettingChanged}} }
            'ok' | ConvertTo-Json
        } finally { $key.Dispose() }
        """;

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int NetGetJoinInformation(string? server, out IntPtr name, out int status);
    [DllImport("netapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int NetGetAadJoinInformation(string? tenant, out IntPtr information);
    [DllImport("netapi32.dll", ExactSpelling = true)]
    private static extern void NetFreeAadJoinInformation(IntPtr information);
    [DllImport("netapi32.dll", ExactSpelling = true)]
    private static extern int NetApiBufferFree(IntPtr buffer);
    [DllImport("mdmregistration.dll", ExactSpelling = true)]
    private static extern int IsDeviceRegisteredWithManagement([MarshalAs(UnmanagedType.Bool)] out bool enrolled,
        uint upnLength, IntPtr upn);
}
