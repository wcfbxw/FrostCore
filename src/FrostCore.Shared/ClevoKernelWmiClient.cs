using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace FrostCore.Shared;

/// <summary>
/// 3-tier Windows Kernel-synchronized ACPI-EC client for all Clevo generations (Skylake LPC through Alder/Raptor Lake eSPI DCHU):
///   Tier 1: Direct Win32 Kernel WMI (advapi32!WmiOpenBlock + WmiExecuteMethodW on {ABBC0F6D-8EA1-11D1-00A0-C90629100000} -> wmiacpi.sys -> acpi.sys WMBB).
///           Zero dependency on root\WMI:CLEVO_GET MOF class or Winmgmt service; works even after Control Center 3.0 is uninstalled.
///   Tier 2: Installed x64 InsydeDCHU.dll bridge (DriverStore / System32 -> AcpiBridge.sys -> acpi.sys \_SB.DCHU._DSM for pure CLV0001/CLV0002 DCHU systems).
///   Tier 3: CIM root\WMI:CLEVO_GET fallback with 4.5s cold-start timeout.
/// Every tier executes 100% inside Windows acpi.sys's kernel EmbeddedControl lock (zero raw 0x62/0x66 port races, zero ACPI Event 15).
/// </summary>
public sealed class ClevoKernelWmiClient : IDisposable
{
    public static ClevoKernelWmiClient Shared { get; } = new();

    private static readonly Guid ClevoWmbbGuid = new("ABBC0F6D-8EA1-11D1-00A0-C90629100000");

    private const uint WMIGUID_QUERY = 0x0001;
    private const uint WMIGUID_SET = 0x0002;
    private const uint WMIGUID_EXECUTE = 0x0010;
    private const uint ERROR_SUCCESS = 0;
    private const uint ERROR_INSUFFICIENT_BUFFER = 122;

    // Universal Clevo WMBB / DCHU._DSM Method IDs
    public const uint MethodGetEcLiveInfoPkg12 = 0x0C; // 12: DEVT / PNVT 256-byte live EC telemetry frame
    public const uint MethodGetFanCount = 0x38;        // 56: GetFANCount
    public const uint MethodFan1Info = 0x63;           // 99: Fan1Info
    public const uint MethodFan2Info = 0x64;           // 100: Fan2Info
    public const uint MethodSetKbLed = 0x67;           // 103: SetKBLED
    public const uint MethodSetFanDuty = 0x68;         // 104: SetFanDuty (Byte0=Fan1, Byte1=Fan2, Byte2=Fan3, Byte3=Fan4)
    public const uint MethodSetFanAutoDuty = 0x69;     // 105: SetFanAutoDuty (bitmask 0x0F)
    public const uint MethodSetH2RamIndex = 0x6B;      // 107: SetH2RAMIndex
    public const uint MethodGetFan12Rpm = 0x70;        // 112: GetFan12RPM
    public const uint MethodGetFan34Rpm = 0x71;        // 113: GetFan34RPM
    public const uint MethodGetH2RamData = 0x73;       // 115: GetH2RAMData
    public const uint MethodWriteH2Ram = 0x75;         // 117: WritetH2RAM
    public const uint MethodBiosSpecialFeature = 0x7A; // 122: BiosSpecialFeature

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint WmiOpenBlock(ref Guid guid, uint desiredAccess, out IntPtr dataBlockObject);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint WmiCloseBlock(IntPtr dataBlockObject);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint WmiExecuteMethodW(
        IntPtr methodDataBlockObject,
        string methodInstanceName,
        uint methodId,
        uint inputBufferSize,
        IntPtr inputBuffer,
        ref uint outputBufferSize,
        IntPtr outputBuffer);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int DchuGetIntegerDelegate(int command, ref int data);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int DchuGetBufferDelegate(int command, [In, Out] byte[] buffer);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int DchuSetDataDelegate(int command, [In] byte[] buffer, int length);

    private IntPtr _wmiBlockHandle = IntPtr.Zero;
    private string? _resolvedInstanceName;

    private IntPtr _dchuLibHandle = IntPtr.Zero;
    private DchuGetIntegerDelegate? _dchuGetInt;
    private DchuGetBufferDelegate? _dchuGetBuf;
    private DchuSetDataDelegate? _dchuSetData;

    private ManagementObject? _cimFallbackInstance;
    private DateTime _lastFailedProbeUtc = DateTime.MinValue;

    public bool IsConnected =>
        (_wmiBlockHandle != IntPtr.Zero && !string.IsNullOrEmpty(_resolvedInstanceName)) ||
        (_dchuLibHandle != IntPtr.Zero && _dchuSetData is not null) ||
        _cimFallbackInstance is not null;

    public bool UsesNativeKernelHandle => _wmiBlockHandle != IntPtr.Zero && !string.IsNullOrEmpty(_resolvedInstanceName);
    public bool UsesInsydeDchuBridge => _dchuLibHandle != IntPtr.Zero && _dchuSetData is not null;
    public string TransportDescription { get; private set; } = "Disconnected";
    public string LastProbeDiagnostic { get; private set; } = "NotProbed";

    public bool EnsureConnected(bool forceImmediate = false)
    {
        lock (EcBusSync.Gate)
        {
            if (IsConnected) return true;

            DateTime now = DateTime.UtcNow;
            if (!forceImmediate && (now - _lastFailedProbeUtc).TotalSeconds < 5.0)
                return false;

            // Tier 1: Direct Win32 Kernel WMI (wmiacpi.sys -> acpi.sys WMBB)
            if (TryBindNativeKernelWmi(out string nativeDiag))
            {
                LastProbeDiagnostic = nativeDiag;
                return true;
            }

            // Tier 2: Installed x64 InsydeDCHU.dll -> AcpiBridge.sys -> acpi.sys \_SB.DCHU._DSM
            if (TryBindInsydeDchuBridge(out string dchuDiag))
            {
                LastProbeDiagnostic = $"{nativeDiag} | {dchuDiag}";
                return true;
            }

            // Tier 3: CIM root\WMI:CLEVO_GET fallback
            if (TryBindCimClevoGet(out string cimDiag))
            {
                LastProbeDiagnostic = $"{nativeDiag} | {dchuDiag} | {cimDiag}";
                return true;
            }

            _lastFailedProbeUtc = now;
            LastProbeDiagnostic = $"{nativeDiag} | {dchuDiag} | {cimDiag}";
            return false;
        }
    }

    private bool TryBindNativeKernelWmi(out string diag)
    {
        Guid guid = ClevoWmbbGuid;
        uint[] accessCandidates =
        [
            WMIGUID_EXECUTE | WMIGUID_QUERY | WMIGUID_SET,
            WMIGUID_EXECUTE | WMIGUID_QUERY,
            WMIGUID_EXECUTE,
            0u
        ];

        IntPtr handle = IntPtr.Zero;
        uint lastOpenErr = 0;
        uint grantedMask = 0;

        foreach (uint mask in accessCandidates)
        {
            uint rc = WmiOpenBlock(ref guid, mask, out IntPtr h);
            if (rc == ERROR_SUCCESS && h != IntPtr.Zero)
            {
                handle = h;
                grantedMask = mask;
                break;
            }
            lastOpenErr = rc;
        }

        if (handle == IntPtr.Zero)
        {
            diag = $"Tier1 WmiOpenBlock(ABBC0F6D) err={lastOpenErr}";
            return false;
        }

        List<string> candidates = BuildCandidatePnp0C14InstanceNames();
        uint lastExecErr = 0;

        foreach (string inst in candidates)
        {
            if (TryRawKernelExecute(handle, inst, MethodGetFan12Rpm, null, out _, out uint err70) ||
                TryRawKernelExecute(handle, inst, MethodGetEcLiveInfoPkg12, null, out _, out uint err0C) ||
                TryRawKernelExecute(handle, inst, MethodGetFanCount, null, out _, out uint err38))
            {
                _wmiBlockHandle = handle;
                _resolvedInstanceName = inst;
                TransportDescription = $"Clevo Kernel WMI ({inst})";
                diag = $"Tier1 NativeKernelWmi OK (mask=0x{grantedMask:X}, inst='{inst}')";
                return true;
            }
            lastExecErr = err70 != 0 ? err70 : err0C;
        }

        _ = WmiCloseBlock(handle);
        diag = $"Tier1 WmiOpenBlock OK but instance probe failed (err={lastExecErr}, tested=[{string.Join(",", candidates)}])";
        return false;
    }

    private static List<string> BuildCandidatePnp0C14InstanceNames()
    {
        var list = new List<string>(14);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static void AddCandidate(List<string> target, HashSet<string> set, string name)
        {
            if (!string.IsNullOrWhiteSpace(name) && set.Add(name))
                target.Add(name);
        }

        try
        {
            using RegistryKey? pnpKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\ACPI\PNP0C14");
            if (pnpKey is not null)
            {
                foreach (string sub in pnpKey.GetSubKeyNames())
                {
                    AddCandidate(list, seen, $@"ACPI\PNP0C14\{sub}_0");
                    AddCandidate(list, seen, $@"ACPI\PNP0C14\{sub}_1");
                }
            }
        }
        catch { }

        foreach (string std in new[]
        {
            @"ACPI\PNP0C14\0_0",
            @"ACPI\PNP0C14\1_0",
            @"ACPI\PNP0C14\2_0",
            @"ACPI\PNP0C14\APGe_0",
            @"ACPI\PNP0C14\WMI_0",
            @"ACPI\PNP0C14\WMI0_0"
        })
        {
            AddCandidate(list, seen, std);
        }

        return list;
    }

    private static bool TryRawKernelExecute(
        IntPtr handle,
        string instanceName,
        uint methodId,
        byte[]? inputBytes,
        out byte[] outputBytes,
        out uint win32Error)
    {
        outputBytes = [];
        win32Error = 0;

        if (InvokeOnce(handle, instanceName, methodId, inputBytes, out outputBytes, out win32Error))
            return true;

        // Clevo WMBB(Arg0, Arg1, Arg2) declares 3 arguments in AML; pass 4 zero bytes if 0-byte getter call was rejected
        if (inputBytes is null || inputBytes.Length == 0)
        {
            if (InvokeOnce(handle, instanceName, methodId, new byte[4], out outputBytes, out uint retryErr))
            {
                win32Error = 0;
                return true;
            }
            if (win32Error == 0) win32Error = retryErr;
        }

        return false;

        static bool InvokeOnce(
            IntPtr h,
            string inst,
            uint mid,
            byte[]? inBuf,
            out byte[] outBuf,
            out uint err)
        {
            outBuf = [];
            uint inSize = (uint)(inBuf?.Length ?? 0);
            uint outCap = 512;
            IntPtr pIn = IntPtr.Zero;
            IntPtr pOut = IntPtr.Zero;

            try
            {
                if (inSize > 0 && inBuf is not null)
                {
                    pIn = Marshal.AllocHGlobal((int)inSize);
                    Marshal.Copy(inBuf, 0, pIn, (int)inSize);
                }

                pOut = Marshal.AllocHGlobal((int)outCap);
                uint outSize = outCap;
                err = WmiExecuteMethodW(h, inst, mid, inSize, pIn, ref outSize, pOut);

                if (err == ERROR_INSUFFICIENT_BUFFER && outSize > outCap && outSize <= 16384)
                {
                    Marshal.FreeHGlobal(pOut);
                    outCap = outSize;
                    pOut = Marshal.AllocHGlobal((int)outCap);
                    err = WmiExecuteMethodW(h, inst, mid, inSize, pIn, ref outSize, pOut);
                }

                if (err != ERROR_SUCCESS)
                    return false;

                if (outSize > 0 && outSize <= outCap)
                {
                    outBuf = new byte[outSize];
                    Marshal.Copy(pOut, outBuf, 0, (int)outSize);
                }
                return true;
            }
            finally
            {
                if (pIn != IntPtr.Zero) Marshal.FreeHGlobal(pIn);
                if (pOut != IntPtr.Zero) Marshal.FreeHGlobal(pOut);
            }
        }
    }

    private bool TryBindInsydeDchuBridge(out string diag)
    {
        List<string> dllCandidates = DiscoverInstalledX64InsydeDchuDlls();
        if (dllCandidates.Count == 0)
        {
            diag = "Tier2 InsydeDCHU.dll not present";
            return false;
        }

        foreach (string dllPath in dllCandidates)
        {
            if (!NativeLibrary.TryLoad(dllPath, out IntPtr lib) || lib == IntPtr.Zero)
                continue;

            bool hasSet = NativeLibrary.TryGetExport(lib, "SetDCHU_Data", out IntPtr pSet);
            bool hasGetInt = NativeLibrary.TryGetExport(lib, "GetDCHU_Data_Integer", out IntPtr pGetInt);
            bool hasGetBuf = NativeLibrary.TryGetExport(lib, "GetDCHU_Data_Buffer", out IntPtr pGetBuf);

            if (hasSet && (hasGetInt || hasGetBuf))
            {
                var getInt = hasGetInt ? Marshal.GetDelegateForFunctionPointer<DchuGetIntegerDelegate>(pGetInt) : null;
                var getBuf = hasGetBuf ? Marshal.GetDelegateForFunctionPointer<DchuGetBufferDelegate>(pGetBuf) : null;
                var setData = Marshal.GetDelegateForFunctionPointer<DchuSetDataDelegate>(pSet);

                // Verify AcpiBridge.sys actually responds on CLV0001/CLV0002
                bool bridgeAlive = false;
                if (getBuf is not null)
                {
                    byte[] probe = new byte[512];
                    try
                    {
                        _ = getBuf((int)MethodGetEcLiveInfoPkg12, probe);
                        for (int i = 0; i < 32; i++)
                        {
                            if (probe[i] != 0) { bridgeAlive = true; break; }
                        }
                    }
                    catch { }
                }
                if (!bridgeAlive && getInt is not null)
                {
                    try
                    {
                        int feat = 0, rpm12 = 0;
                        _ = getInt((int)MethodBiosSpecialFeature, ref feat);
                        _ = getInt((int)MethodGetFan12Rpm, ref rpm12);
                        bridgeAlive = feat != 0 || rpm12 != 0;
                    }
                    catch { }
                }

                if (bridgeAlive)
                {
                    _dchuLibHandle = lib;
                    _dchuGetInt = getInt;
                    _dchuGetBuf = getBuf;
                    _dchuSetData = setData;
                    TransportDescription = "Clevo AcpiBridge DCHU";
                    diag = $"Tier2 InsydeDCHU OK ('{dllPath}')";
                    return true;
                }
            }

            try { NativeLibrary.Free(lib); } catch { }
        }

        diag = $"Tier2 InsydeDCHU found ({dllCandidates.Count}) but AcpiBridge probe returned 0";
        return false;
    }

    private static List<string> DiscoverInstalledX64InsydeDchuDlls()
    {
        var result = new List<string>(6);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static void TryAddX64Dll(List<string> list, HashSet<string> set, string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) || !set.Add(path))
                return;

            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var br = new BinaryReader(fs);
                if (fs.Length < 256 || br.ReadUInt16() != 0x5A4D) return; // 'MZ'
                fs.Seek(0x3C, SeekOrigin.Begin);
                int peOffset = br.ReadInt32();
                if (peOffset <= 0 || peOffset + 6 >= fs.Length) return;
                fs.Seek(peOffset, SeekOrigin.Begin);
                if (br.ReadUInt32() != 0x00004550) return; // 'PE\0\0'
                ushort machine = br.ReadUInt16();
                if (machine == 0x8664) // IMAGE_FILE_MACHINE_AMD64
                    list.Add(path);
            }
            catch { }
        }

        // 1. Running DCHUService.exe folder (fastest & exact match on DCHU systems like NH5xJNX)
        try
        {
            foreach (Process p in Process.GetProcessesByName("DCHUService"))
            {
                using (p)
                {
                    try
                    {
                        string? dir = Path.GetDirectoryName(p.MainModule?.FileName);
                        if (!string.IsNullOrEmpty(dir))
                            TryAddX64Dll(result, seen, Path.Combine(dir, "InsydeDCHU.dll"));
                    }
                    catch { }
                }
            }
        }
        catch { }

        // 2. System32 & Program Files ControlCenter directories
        string sys32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
        TryAddX64Dll(result, seen, Path.Combine(sys32, "InsydeDCHU.dll"));

        foreach (string root in new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
        })
        {
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;
            try
            {
                foreach (string ccDir in Directory.EnumerateDirectories(root, "ControlCenter*"))
                {
                    TryAddX64Dll(result, seen, Path.Combine(ccDir, "InsydeDCHU.dll"));
                }
            }
            catch { }
        }

        // 3. Windows DriverStore FileRepository (fast flat check across all driver packages regardless of OEM .inf naming)
        try
        {
            string repo = Path.Combine(sys32, "DriverStore", "FileRepository");
            if (Directory.Exists(repo))
            {
                foreach (string pkgDir in Directory.EnumerateDirectories(repo))
                {
                    TryAddX64Dll(result, seen, Path.Combine(pkgDir, "InsydeDCHU.dll"));
                    TryAddX64Dll(result, seen, Path.Combine(pkgDir, "x64", "InsydeDCHU.dll"));
                }
            }
        }
        catch { }

        // 4. Installed DCHU companion UWP/MSIX packages under WindowsApps (readable from elevated --worker)
        try
        {
            string winApps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");
            if (Directory.Exists(winApps))
            {
                foreach (string pattern in new[] { "*FanSpeedSetting*", "*ControlCenter*", "*CLEVO*", "*Insyde*" })
                {
                    foreach (string appDir in Directory.EnumerateDirectories(winApps, pattern))
                    {
                        TryAddX64Dll(result, seen, Path.Combine(appDir, "InsydeDCHU.dll"));
                        TryAddX64Dll(result, seen, Path.Combine(appDir, "x64", "InsydeDCHU.dll"));
                    }
                }
            }
        }
        catch { }

        return result;
    }

    private bool TryBindCimClevoGet(out string diag)
    {
        try
        {
            var opts = new System.Management.EnumerationOptions
            {
                Timeout = TimeSpan.FromMilliseconds(4500),
                ReturnImmediately = false
            };
            using var searcher = new ManagementObjectSearcher(
                new ManagementScope(@"root\WMI"),
                new ObjectQuery("SELECT * FROM CLEVO_GET"),
                opts);

            foreach (ManagementObject inst in searcher.Get())
            {
                _cimFallbackInstance = inst;
                string instName = inst["InstanceName"]?.ToString() ?? "CLEVO_GET";
                TransportDescription = $"Clevo CIM-WMI ({instName})";
                diag = $"Tier3 CLEVO_GET OK ('{instName}')";
                return true;
            }
            diag = "Tier3 CLEVO_GET returned 0 instances";
        }
        catch (Exception ex)
        {
            diag = $"Tier3 CLEVO_GET err={ex.GetType().Name}:{ex.Message}";
        }
        return false;
    }

    public bool TryGetUInt32(uint methodId, string cimMethodName, out uint value)
    {
        value = 0;
        lock (EcBusSync.Gate)
        {
            if (!EnsureConnected()) return false;

            if (UsesNativeKernelHandle && _resolvedInstanceName is not null)
            {
                if (TryRawKernelExecute(_wmiBlockHandle, _resolvedInstanceName, methodId, null, out byte[] bytes, out _))
                {
                    if (bytes.Length >= 4) { value = BitConverter.ToUInt32(bytes, 0); return true; }
                    if (bytes.Length >= 2) { value = BitConverter.ToUInt16(bytes, 0); return true; }
                    if (bytes.Length == 1) { value = bytes[0]; return true; }
                }
            }

            if (UsesInsydeDchuBridge && _dchuGetInt is not null)
            {
                try
                {
                    int raw = 0;
                    _ = _dchuGetInt((int)methodId, ref raw);
                    value = unchecked((uint)raw);
                    return true;
                }
                catch { }
            }

            if (_cimFallbackInstance is not null)
            {
                try
                {
                    using ManagementBaseObject? outParams = _cimFallbackInstance.InvokeMethod(cimMethodName, null, null);
                    if (outParams?["Data"] is not null)
                    {
                        value = Convert.ToUInt32(outParams["Data"]);
                        return true;
                    }
                }
                catch
                {
                    ResetConnectionUnsafe();
                }
            }
        }
        return false;
    }

    public bool TryGetBuffer(uint methodId, string cimMethodName, out byte[] buffer)
    {
        buffer = [];
        lock (EcBusSync.Gate)
        {
            if (!EnsureConnected()) return false;

            if (UsesNativeKernelHandle && _resolvedInstanceName is not null)
            {
                if (TryRawKernelExecute(_wmiBlockHandle, _resolvedInstanceName, methodId, null, out byte[] raw, out _) &&
                    raw.Length >= 25)
                {
                    buffer = raw;
                    return true;
                }
            }

            if (UsesInsydeDchuBridge && _dchuGetBuf is not null)
            {
                try
                {
                    byte[] buf = new byte[512];
                    _ = _dchuGetBuf((int)methodId, buf);
                    for (int i = 0; i < 32; i++)
                    {
                        if (buf[i] != 0)
                        {
                            buffer = buf;
                            return true;
                        }
                    }
                }
                catch { }
            }

            if (_cimFallbackInstance is not null)
            {
                try
                {
                    using ManagementBaseObject? outParams = _cimFallbackInstance.InvokeMethod(cimMethodName, null, null);
                    if (outParams?["Data"] is byte[] arr && arr.Length >= 25)
                    {
                        buffer = arr;
                        return true;
                    }
                }
                catch
                {
                    ResetConnectionUnsafe();
                }
            }
        }
        return false;
    }

    public bool TrySetUInt32(uint methodId, string cimMethodName, uint argData, out ushort returnCode)
    {
        returnCode = 0xFFFF;
        lock (EcBusSync.Gate)
        {
            if (!EnsureConnected()) return false;

            if (UsesNativeKernelHandle && _resolvedInstanceName is not null)
            {
                byte[] inBytes = BitConverter.GetBytes(argData);
                if (TryRawKernelExecute(_wmiBlockHandle, _resolvedInstanceName, methodId, inBytes, out byte[] outBytes, out _))
                {
                    if (outBytes.Length >= 2) returnCode = BitConverter.ToUInt16(outBytes, 0);
                    else if (outBytes.Length == 1) returnCode = outBytes[0];
                    else returnCode = 0;
                    return true;
                }
            }

            if (UsesInsydeDchuBridge && _dchuSetData is not null)
            {
                try
                {
                    byte[] payload = BitConverter.GetBytes(argData);
                    _ = _dchuSetData((int)methodId, payload, 4);
                    returnCode = (ushort)methodId;
                    return true;
                }
                catch { }
            }

            if (_cimFallbackInstance is not null)
            {
                try
                {
                    using ManagementBaseObject inParams = _cimFallbackInstance.GetMethodParameters(cimMethodName);
                    inParams["Data"] = argData;
                    using ManagementBaseObject? outParams = _cimFallbackInstance.InvokeMethod(cimMethodName, inParams, null);
                    if (outParams?["Data1"] is not null)
                        returnCode = Convert.ToUInt16(outParams["Data1"]);
                    else
                        returnCode = 0;
                    return true;
                }
                catch
                {
                    ResetConnectionUnsafe();
                }
            }
        }
        return false;
    }

    private void ResetConnectionUnsafe()
    {
        if (_wmiBlockHandle != IntPtr.Zero)
        {
            try { _ = WmiCloseBlock(_wmiBlockHandle); } catch { }
            _wmiBlockHandle = IntPtr.Zero;
        }
        _resolvedInstanceName = null;

        if (_dchuLibHandle != IntPtr.Zero)
        {
            try { NativeLibrary.Free(_dchuLibHandle); } catch { }
            _dchuLibHandle = IntPtr.Zero;
        }
        _dchuGetInt = null;
        _dchuGetBuf = null;
        _dchuSetData = null;

        try { _cimFallbackInstance?.Dispose(); } catch { }
        _cimFallbackInstance = null;
    }

    public void Dispose()
    {
        lock (EcBusSync.Gate)
        {
            ResetConnectionUnsafe();
        }
    }
}
