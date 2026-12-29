using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

public static class Win32ProcessTestHost
{
    public sealed class Result
    {
        public int ExitCode { get; set; }
        public string Stdout { get; set; }
        public string Stderr { get; set; }
        public long ElapsedMilliseconds { get; set; }
    }

    const uint ExtendedStartup = 0x00080000, UnicodeEnvironment = 0x400, NoWindow = 0x08000000, NewConsole = 0x10;
    const uint StartUseStdHandles = 0x100, KillOnClose = 0x2000;
    const int HandleList = 0x00020002, JobList = 0x0002000D, CaptureLimit = 8192;

    [StructLayout(LayoutKind.Sequential)]
    struct SecurityAttributes { public int Size; public IntPtr Descriptor; public int Inherit; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct StartupInfo
    {
        public int Size;
        public IntPtr Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
        public short Show, ReservedCount;
        public IntPtr ReservedBytes, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct StartupInfoEx { public StartupInfo Startup; public IntPtr Attributes; }

    [StructLayout(LayoutKind.Sequential)]
    struct ProcessInfo { public IntPtr Process, Thread; public int ProcessId, ThreadId; }

    [StructLayout(LayoutKind.Sequential)]
    struct BasicLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public UIntPtr MinWorkingSet, MaxWorkingSet;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct IoCounters
    {
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ExtendedLimits
    {
        public BasicLimits Basic;
        public IoCounters Io;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr process, uint access, out SafeFileHandle token);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool CreateRestrictedToken(SafeFileHandle token, uint flags,
        uint disableCount, IntPtr disable, uint deleteCount, IntPtr delete, uint restrictCount, IntPtr restrict, out SafeFileHandle restricted);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, ref SecurityAttributes sa, uint size);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetHandleInformation(SafeFileHandle handle, uint mask, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)] static extern SafeFileHandle CreateJobObjectW(IntPtr attributes, IntPtr name);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref ExtendedLimits info, int size);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref UIntPtr bytes);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags,
        UIntPtr attribute, IntPtr value, UIntPtr size, IntPtr previous, IntPtr returned);
    [DllImport("kernel32.dll")] static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern bool CreateProcessW(
        string app, StringBuilder command, IntPtr processAttributes, IntPtr threadAttributes, bool inheritHandles, uint flags,
        IntPtr environment, string directory, ref StartupInfoEx startup, out ProcessInfo process);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern bool CreateProcessAsUserW(SafeFileHandle token,
        string app, StringBuilder command, IntPtr processAttributes, IntPtr threadAttributes, bool inheritHandles, uint flags,
        IntPtr environment, string directory, ref StartupInfoEx startup, out ProcessInfo process);
    [DllImport("kernel32.dll", SetLastError = true)] static extern uint WaitForSingleObject(SafeFileHandle process, uint timeout);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetExitCodeProcess(SafeFileHandle process, out int code);
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern IntPtr CreateWindowStationW(string name, uint flags, uint access, ref SecurityAttributes security);
    [DllImport("user32.dll")] static extern IntPtr GetProcessWindowStation();
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr GetThreadDesktop(uint threadId);
    [DllImport("user32.dll", SetLastError = true)] static extern bool SetProcessWindowStation(IntPtr station);
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern IntPtr CreateDesktopW(string name, IntPtr device, IntPtr mode, uint flags, uint access, ref SecurityAttributes security);
    [DllImport("user32.dll", SetLastError = true)] static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll", SetLastError = true)] static extern bool CloseWindowStation(IntPtr station);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string text, uint revision, out IntPtr descriptor, IntPtr size);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr memory);

    // CI-only, noninteractive objects; never changes an existing desktop or its ACL.
    sealed class FixtureDesktop : IDisposable
    {
        static readonly object CreationGate = new object();
        IntPtr station, desktop;
        public string Path { get; private set; }

        public FixtureDesktop()
        {
            lock (CreationGate)
            {
                using (var identity = WindowsIdentity.GetCurrent())
                {
                    string sid = identity.User.Value;
                    string name = "ContextHubFixture_" + Guid.NewGuid().ToString("N");
                    IntPtr previous = GetProcessWindowStation();
                    Check(previous != IntPtr.Zero, "GetProcessWindowStation");
                    uint threadId = GetCurrentThreadId();
                    IntPtr previousDesktop = GetThreadDesktop(threadId);
                    Check(previousDesktop != IntPtr.Zero, "GetThreadDesktop");
                    try
                    {
                        var failures = new List<Exception>();
                        // A fresh thread has no PowerShell windows or hooks. Its desktop association
                        // ends on thread exit, so the caller's existing desktop is never switched.
                        var creator = new Thread(() =>
                        {
                            IntPtr descriptor = IntPtr.Zero;
                            try
                            {
                                Check(ConvertStringSecurityDescriptorToSecurityDescriptorW(
                                    "O:BAG:BAD:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GA;;;" + sid + ")", 1, out descriptor, IntPtr.Zero), "Fixture desktop security");
                                var security = new SecurityAttributes { Size = Marshal.SizeOf<SecurityAttributes>(), Descriptor = descriptor };
                                station = CreateWindowStationW(name, 1, 0x000F037F, ref security);
                                Check(station != IntPtr.Zero, "CreateWindowStationW unique fixture");
                                Check(SetProcessWindowStation(station), "SetProcessWindowStation fixture creation");
                                desktop = CreateDesktopW("Fixture", IntPtr.Zero, IntPtr.Zero, 0, 0x000F01FF, ref security);
                                Check(desktop != IntPtr.Zero, "CreateDesktopW fixture");
                            }
                            catch (Exception error) { failures.Add(error); }
                            finally
                            {
                                try { Check(SetProcessWindowStation(previous), "Restore parent window station"); }
                                catch (Exception error) { failures.Add(error); }
                                if (descriptor != IntPtr.Zero) LocalFree(descriptor);
                            }
                        });
                        creator.IsBackground = true;
                        creator.Start();
                        if (!creator.Join(5000))
                        {
                            // The creator may still own handles or the process station. Never race
                            // cleanup or launch a child; the CI finally step owns filesystem cleanup.
                            Console.Error.WriteLine("Fixture desktop creation exceeded 5000ms; aborting this test process.");
                            Environment.Exit(2);
                        }
                        if (failures.Count != 0) throw new AggregateException("Fixture desktop operations failed", failures);
                        Check(GetProcessWindowStation() == previous && GetThreadDesktop(threadId) == previousDesktop,
                            "Parent station and thread desktop restored");
                        Path = name + "\\Fixture";
                    }
                    catch (Exception error)
                    {
                        try { Dispose(); }
                        catch (Exception cleanup) { throw new AggregateException("Fixture desktop creation and cleanup failed", error, cleanup); }
                        throw;
                    }
                }
            }
        }

        public void Dispose()
        {
            var failures = new List<Exception>();
            if (desktop != IntPtr.Zero)
            {
                IntPtr owned = desktop; desktop = IntPtr.Zero;
                if (!CloseDesktop(owned)) failures.Add(new Win32Exception(Marshal.GetLastWin32Error(), "Close fixture desktop"));
            }
            if (station != IntPtr.Zero)
            {
                IntPtr owned = station; station = IntPtr.Zero;
                // This API does not promise a meaningful GetLastError value.
                if (!CloseWindowStation(owned)) failures.Add(new InvalidOperationException("Close fixture window station rejected"));
            }
            if (failures.Count != 0) throw new AggregateException("Fixture desktop cleanup failed", failures);
        }
    }

    static void Check(bool success, string api)
    {
        if (!success) throw new Win32Exception(Marshal.GetLastWin32Error(), api);
    }

    // Environment deliberately has no CI credentials. Extras are limited to synthetic smoke inputs.
    static string MakeEnvironment(IDictionary extras)
    {
        var clean = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in new[] { "SystemRoot", "windir", "SystemDrive", "TEMP", "TMP", "USERPROFILE", "APPDATA", "LOCALAPPDATA" })
        {
            string value = Environment.GetEnvironmentVariable(name);
            if (!String.IsNullOrEmpty(value)) clean[name] = value;
        }
        foreach (DictionaryEntry item in extras)
        {
            string key = (string)item.Key;
            var allowed = new[] { "PGOPTIONS", "DOTNET_STARTUP_HOOKS", "PSModulePath", "SSH_ORIGINAL_COMMAND" };
            if (Array.IndexOf(allowed, key) < 0) throw new ArgumentException("Unexpected fixture environment name");
            // PowerShell IDictionary values can be wrapped PSObjects even for string paths.
            string value = Convert.ToString(item.Value, System.Globalization.CultureInfo.InvariantCulture);
            if (value.IndexOf('\0') >= 0) throw new ArgumentException("Invalid fixture environment value");
            clean[key] = value;
        }
        var result = new StringBuilder();
        foreach (var pair in clean) result.Append(pair.Key).Append('=').Append(pair.Value).Append('\0');
        return result.Append('\0').ToString();
    }

    static byte[] Capture(FileStream pipe)
    {
        byte[] buffer = new byte[1024];
        using (var result = new MemoryStream())
        {
            int count;
            while ((count = pipe.Read(buffer, 0, buffer.Length)) != 0)
            {
                if (result.Length + count > CaptureLimit) throw new IOException("Fixture capture exceeded 8192 bytes");
                result.Write(buffer, 0, count);
            }
            return result.ToArray();
        }
    }

    // Arguments are fixed fixture literals from the caller script. No shell, password or new principal.
    public static Result Run(string executable, string arguments, string directory, byte[] input,
        bool closeInput, IDictionary extras, int timeoutMs, bool verifyGrandchildExit = false, bool newConsole = false)
    {
        if (!Path.IsPathFullyQualified(executable) || executable.Contains("\"") ||
            !Path.IsPathFullyQualified(directory) || input.Length > 4097 || timeoutMs < 1000 || timeoutMs > 75000)
            throw new ArgumentException("Fixture invocation outside bounds");

        using (var identity = WindowsIdentity.GetCurrent())
        {
            bool administrator = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            SafeFileHandle restricted = null;
            try
            {
                if (administrator)
                {
                    SafeFileHandle caller;
                    Check(OpenProcessToken(GetCurrentProcess(), 0x000B, out caller), "OpenProcessToken");
                    using (caller)
                    {
                        // DISABLE_MAX_PRIVILEGE | LUA_TOKEN; user SID remains the actual runner SID.
                        Check(CreateRestrictedToken(caller, 0x05, 0, IntPtr.Zero, 0, IntPtr.Zero, 0, IntPtr.Zero,
                            out restricted), "CreateRestrictedToken");
                    }
                    using (var reduced = new WindowsIdentity(restricted.DangerousGetHandle()))
                    {
                        if (!identity.User.Equals(reduced.User) || new WindowsPrincipal(reduced).IsInRole(WindowsBuiltInRole.Administrator))
                            throw new InvalidOperationException("Restricted runner token did not preserve SID and remove administrator membership");
                    }
                }
                return Launch(executable, arguments, directory, input, closeInput, extras, timeoutMs, restricted, verifyGrandchildExit, newConsole);
            }
            finally { if (restricted != null) restricted.Dispose(); }
        }
    }

    static void RequireNativeGrandchildExit(string stdout)
    {
        using (var response = JsonDocument.Parse(stdout))
        {
            var observed = response.RootElement.GetProperty("grandchild");
            int id = observed.GetProperty("id").GetInt32();
            string start = observed.GetProperty("start").GetString();
            if (id <= 0 || !Int64.TryParse(start, out long ticks) || ticks <= 0)
                throw new InvalidDataException("Fixture returned an invalid grandchild process identity");
            try
            {
                using (var descendant = Process.GetProcessById(id))
                {
                    if (descendant.HasExited || descendant.StartTime.ToUniversalTime().Ticks != ticks) return;
                    if (!descendant.WaitForExit(3000))
                        throw new InvalidOperationException("Native launcher left the real grandchild alive before outer cleanup");
                }
            }
            catch (ArgumentException) { /* The original PID is gone. */ }
        }
    }

    static Result Launch(string executable, string arguments, string directory, byte[] input, bool closeInput,
        IDictionary extras, int timeoutMs, SafeFileHandle restricted, bool verifyGrandchildExit, bool newConsole)
    {
        SafeFileHandle stdinChild = null, stdinParent = null, stdoutParent = null, stdoutChild = null,
            stderrParent = null, stderrChild = null, job = null;
        IntPtr list = IntPtr.Zero, handles = IntPtr.Zero, jobValue = IntPtr.Zero, environment = IntPtr.Zero, desktopName = IntPtr.Zero;
        FixtureDesktop fixtureDesktop = null;
        bool listInitialized = false;
        try
        {
            var sa = new SecurityAttributes { Size = Marshal.SizeOf<SecurityAttributes>(), Inherit = 1 };
            Check(CreatePipe(out stdinChild, out stdinParent, ref sa, 8192), "CreatePipe stdin");
            Check(CreatePipe(out stdoutParent, out stdoutChild, ref sa, 8192), "CreatePipe stdout");
            Check(CreatePipe(out stderrParent, out stderrChild, ref sa, 8192), "CreatePipe stderr");
            foreach (SafeFileHandle parent in new[] { stdinParent, stdoutParent, stderrParent })
                Check(SetHandleInformation(parent, 1, 0), "SetHandleInformation");

            job = CreateJobObjectW(IntPtr.Zero, IntPtr.Zero);
            Check(!job.IsInvalid, "CreateJobObjectW");
            var limits = new ExtendedLimits { Basic = new BasicLimits { Flags = KillOnClose } };
            Check(SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf<ExtendedLimits>()), "SetInformationJobObject");

            UIntPtr bytes = UIntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 2, 0, ref bytes);
            if (bytes == UIntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "Attribute size");
            list = Marshal.AllocHGlobal(checked((int)bytes.ToUInt64()));
            Check(InitializeProcThreadAttributeList(list, 2, 0, ref bytes), "InitializeProcThreadAttributeList");
            listInitialized = true;
            handles = Marshal.AllocHGlobal(IntPtr.Size * 3);
            Marshal.WriteIntPtr(handles, 0, stdinChild.DangerousGetHandle());
            Marshal.WriteIntPtr(handles, IntPtr.Size, stdoutChild.DangerousGetHandle());
            Marshal.WriteIntPtr(handles, IntPtr.Size * 2, stderrChild.DangerousGetHandle());
            jobValue = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(jobValue, job.DangerousGetHandle());
            Check(UpdateProcThreadAttribute(list, 0, (UIntPtr)HandleList, handles, (UIntPtr)(IntPtr.Size * 3), IntPtr.Zero, IntPtr.Zero), "Handle allowlist");
            Check(UpdateProcThreadAttribute(list, 0, (UIntPtr)JobList, jobValue, (UIntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero), "Outer fixture job");

            fixtureDesktop = new FixtureDesktop();
            desktopName = Marshal.StringToHGlobalUni(fixtureDesktop.Path);
            var startup = new StartupInfoEx
            {
                Attributes = list,
                Startup = new StartupInfo
                {
                    Size = Marshal.SizeOf<StartupInfoEx>(),
                    Desktop = desktopName,
                    Flags = (int)StartUseStdHandles | (newConsole ? 1 : 0), // STARTF_USESHOWWINDOW with SW_HIDE=0.
                    Input = stdinChild.DangerousGetHandle(),
                    Output = stdoutChild.DangerousGetHandle(),
                    Error = stderrChild.DangerousGetHandle()
                }
            };
            var command = new StringBuilder("\"" + executable + "\"" + (String.IsNullOrEmpty(arguments) ? "" : " " + arguments));
            environment = Marshal.StringToHGlobalUni(MakeEnvironment(extras));
            uint flags = ExtendedStartup | UnicodeEnvironment | (newConsole ? NewConsole : NoWindow);
            var clock = Stopwatch.StartNew();
            ProcessInfo process;
            if (restricted == null)
                Check(CreateProcessW(executable, command, IntPtr.Zero, IntPtr.Zero, true, flags, environment, directory, ref startup, out process), "CreateProcessW");
            else
                Check(CreateProcessAsUserW(restricted, executable, command, IntPtr.Zero, IntPtr.Zero, true, flags, environment, directory, ref startup, out process), "CreateProcessAsUserW (restricted existing runner token)");

            using (var processHandle = new SafeFileHandle(process.Process, true))
            using (var threadHandle = new SafeFileHandle(process.Thread, true))
            using (var output = new FileStream(stdoutParent, FileAccess.Read))
            using (var error = new FileStream(stderrParent, FileAccess.Read))
            using (var stdin = new FileStream(stdinParent, FileAccess.Write))
            {
                stdinChild.Dispose(); stdoutChild.Dispose(); stderrChild.Dispose();
                Task<byte[]> stdout = Task.Run(() => Capture(output));
                Task<byte[]> stderr = Task.Run(() => Capture(error));
                Task writer = Task.Run(() =>
                {
                    try { stdin.Write(input, 0, input.Length); stdin.Flush(); }
                    catch (IOException ex) when ((ex.HResult & 0xFFFF) == 109 || (ex.HResult & 0xFFFF) == 232)
                    { /* Early launcher refusal can close stdin before the fixture writes. */ }
                    finally { if (closeInput) stdin.Dispose(); }
                });
                try
                {
                    uint wait;
                    do
                    {
                        if (stdout.IsFaulted || stderr.IsFaulted || writer.IsFaulted)
                            throw new IOException("Fixture stdio failed or exceeded bound");
                        if (clock.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("Outer fixture deadline exceeded");
                        wait = WaitForSingleObject(processHandle, 40);
                        if (wait != 0 && wait != 258) Check(false, "WaitForSingleObject");
                    } while (wait == 258);

                    int exit;
                    Check(GetExitCodeProcess(processHandle, out exit), "GetExitCodeProcess");
                    if (!Task.WaitAll(new Task[] { stdout, stderr, writer }, 2000))
                        throw new TimeoutException("Fixture pipe drain exceeded deadline or descendants retained handles");
                    string captured = Encoding.UTF8.GetString(stdout.Result);
                    if (verifyGrandchildExit && exit == 0) RequireNativeGrandchildExit(captured);
                    return new Result
                    {
                        ExitCode = exit,
                        Stdout = captured,
                        Stderr = Encoding.UTF8.GetString(stderr.Result),
                        ElapsedMilliseconds = clock.ElapsedMilliseconds
                    };
                }
                finally
                {
                    // Always stop only processes created by this helper. It never reaps unrelated jobs.
                    job.Dispose();
                    try { Task.WaitAll(new Task[] { stdout, stderr, writer }, 1000); } catch (AggregateException) { }
                }
            }
        }
        finally
        {
            if (job != null) job.Dispose();
            foreach (var pipe in new[] { stdinChild, stdinParent, stdoutParent, stdoutChild, stderrParent, stderrChild })
                if (pipe != null) pipe.Dispose();
            if (listInitialized) DeleteProcThreadAttributeList(list);
            if (fixtureDesktop != null) fixtureDesktop.Dispose();
            foreach (IntPtr pointer in new[] { list, handles, jobValue, environment, desktopName })
                if (pointer != IntPtr.Zero) Marshal.FreeHGlobal(pointer);
        }
    }
}
