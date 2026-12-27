// Windows-only native bootstrap. No CLR, shell, caller arguments, credentials or database access.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <aclapi.h>
#include <sddl.h>
#include <userenv.h>
#include <bcrypt.h>
#include <algorithm>
#include <array>
#include <cstdint>
#include <memory>
#include <stdexcept>
#include <string>
#include <vector>

#pragma comment(lib, "advapi32.lib")
#pragma comment(lib, "userenv.lib")
#pragma comment(lib, "bcrypt.lib")

namespace {
constexpr DWORD InputLimit = 4096;
constexpr DWORD InputWait = 5000;
constexpr DWORD ChildWait = 45000;
constexpr DWORD OutputLimit = 4096;
constexpr std::uint64_t HashLimit = 512ULL * 1024 * 1024;
constexpr char Unknown[] = "{\"version\":1,\"status\":\"Unproven\"}\n";
HANDLE ActiveJob = nullptr; // Main-thread-owned; never inherited.

void KillActiveJob() noexcept {
    if (ActiveJob) {
        HANDLE job = ActiveJob;
        ActiveJob = nullptr;
        TerminateJobObject(job, 1);
    }
}

struct Handle {
    HANDLE value = nullptr;
    Handle() = default;
    explicit Handle(HANDLE v) : value(v) {}
    Handle(const Handle&) = delete;
    Handle& operator=(const Handle&) = delete;
    Handle(Handle&& other) noexcept : value(other.release()) {}
    Handle& operator=(Handle&& other) noexcept { reset(other.release()); return *this; }
    ~Handle() { reset(); }
    HANDLE release() noexcept { HANDLE v = value; value = nullptr; return v; }
    void reset(HANDLE v = nullptr) noexcept {
        if (value && value != INVALID_HANDLE_VALUE) {
            if (value == ActiveJob) ActiveJob = nullptr;
            CloseHandle(value);
        }
        value = v;
    }
};

void Require(bool condition) {
    if (!condition) { KillActiveJob(); throw std::runtime_error("bootstrap rejected"); }
}
struct Writer {
    HANDLE pipe;
    const char* bytes;
    DWORD length;
    bool failed = false;
};
DWORD WINAPI WriteBounded(void* argument) {
    auto* writer = static_cast<Writer*>(argument);
    DWORD offset = 0;
    while (offset < writer->length) {
        DWORD written = 0;
        if (!WriteFile(writer->pipe, writer->bytes + offset, writer->length - offset, &written, nullptr) || !written) {
            writer->failed = true;
            return 0;
        }
        offset += written;
    }
    return 0;
}
bool Emit(const char* bytes, DWORD length, DWORD timeout = 1000) {
    if (!timeout) return false;
    Writer writer{GetStdHandle(STD_OUTPUT_HANDLE), bytes, length};
    Handle thread(CreateThread(nullptr, 0, WriteBounded, &writer, 0, nullptr));
    if (!thread.value) return false;
    if (WaitForSingleObject(thread.value, timeout) != WAIT_OBJECT_0) {
        CancelSynchronousIo(thread.value);
        if (WaitForSingleObject(thread.value, 1000) != WAIT_OBJECT_0) ExitProcess(1);
        return false; // Never append another envelope after a partial or blocked response.
    }
    return !writer.failed;
}
[[noreturn]] void ExitUnknown() {
    KillActiveJob();
    Emit(Unknown, static_cast<DWORD>(sizeof(Unknown) - 1));
    ExitProcess(1); // Also ends any cancelled input thread before its context can be destroyed.
}

std::wstring Utf8(const std::string& text) {
    Require(!text.empty() && text.size() <= 1048576 && text.find('\0') == std::string::npos);
    int length = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, text.data(), static_cast<int>(text.size()), nullptr, 0);
    Require(length > 0);
    std::wstring result(static_cast<size_t>(length), L'\0');
    Require(MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, text.data(), static_cast<int>(text.size()), result.data(), length) == length);
    return result;
}

std::wstring Root() {
    std::wstring path(32768, L'\0');
    DWORD size = GetModuleFileNameW(nullptr, path.data(), static_cast<DWORD>(path.size()));
    Require(size > 3 && size < path.size());
    path.resize(size);
    Require(path[1] == L':' && path[2] == L'\\' && path.find(L'"') == std::wstring::npos);
    Require(GetDriveTypeW(path.substr(0, 3).c_str()) == DRIVE_FIXED);
    size_t slash = path.find_last_of(L'\\');
    Require(slash > 2);
    Require(_wcsicmp(path.substr(slash + 1).c_str(), L"BrokerLauncher.exe") == 0);
    return path.substr(0, slash);
}

void TrustedAcl(const std::wstring& path, bool directory) {
    PSID owner = nullptr;
    PACL dacl = nullptr;
    PSECURITY_DESCRIPTOR descriptor = nullptr;
    Require(GetNamedSecurityInfoW(const_cast<wchar_t*>(path.c_str()), SE_FILE_OBJECT,
        OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION, &owner, nullptr, &dacl, nullptr, &descriptor) == ERROR_SUCCESS);
    std::unique_ptr<void, decltype(&LocalFree)> cleanup(descriptor, LocalFree);
    std::array<BYTE, SECURITY_MAX_SID_SIZE> system{}, administrators{};
    DWORD systemSize = static_cast<DWORD>(system.size()), adminSize = static_cast<DWORD>(administrators.size());
    Require(CreateWellKnownSid(WinLocalSystemSid, nullptr, system.data(), &systemSize) != FALSE);
    Require(CreateWellKnownSid(WinBuiltinAdministratorsSid, nullptr, administrators.data(), &adminSize) != FALSE);
    auto trusted = [&](PSID sid) { return EqualSid(sid, system.data()) || EqualSid(sid, administrators.data()); };
    Require(owner && dacl && trusted(owner));
    SECURITY_DESCRIPTOR_CONTROL control = 0;
    DWORD revision = 0;
    Require(GetSecurityDescriptorControl(descriptor, &control, &revision) != FALSE);
    if (directory) Require((control & SE_DACL_PROTECTED) != 0);
    for (DWORD i = 0; i < dacl->AceCount; ++i) {
        void* raw = nullptr;
        Require(GetAce(dacl, i, &raw) != FALSE);
        const auto* header = static_cast<const ACE_HEADER*>(raw);
        if (header->AceFlags & INHERIT_ONLY_ACE) continue;
        if (header->AceType == ACCESS_DENIED_ACE_TYPE) continue;
        Require(header->AceType == ACCESS_ALLOWED_ACE_TYPE);
        const auto* ace = static_cast<const ACCESS_ALLOWED_ACE*>(raw);
        if (trusted(const_cast<DWORD*>(&ace->SidStart))) continue;
        constexpr DWORD unsafe = GENERIC_ALL | GENERIC_WRITE | WRITE_DAC | WRITE_OWNER | DELETE |
            FILE_WRITE_DATA | FILE_APPEND_DATA | FILE_WRITE_EA | FILE_WRITE_ATTRIBUTES | FILE_DELETE_CHILD;
        Require((ace->Mask & unsafe) == 0);
    }
}

std::vector<Handle> LockAncestors(const std::wstring& root) {
    std::vector<Handle> held;
    for (std::wstring node = root;;) {
        DWORD attributes = GetFileAttributesW(node.c_str());
        Require(attributes != INVALID_FILE_ATTRIBUTES && (attributes & FILE_ATTRIBUTE_DIRECTORY) && !(attributes & FILE_ATTRIBUTE_REPARSE_POINT));
        Handle handle(CreateFileW(node.c_str(), FILE_READ_ATTRIBUTES, FILE_SHARE_READ, nullptr,
            OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, nullptr));
        Require(handle.value != INVALID_HANDLE_VALUE);
        held.push_back(std::move(handle));
        if (node.size() == 3) break;
        size_t slash = node.find_last_of(L'\\');
        Require(slash != std::wstring::npos);
        node.resize(slash == 2 ? 3 : slash);
    }
    return held;
}

Handle OpenPinned(const std::wstring& path, std::uint64_t maximum, std::uint64_t& size) {
    DWORD attributes = GetFileAttributesW(path.c_str());
    Require(attributes != INVALID_FILE_ATTRIBUTES && !(attributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)));
    TrustedAcl(path, false);
    Handle file(CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING,
        FILE_FLAG_SEQUENTIAL_SCAN | FILE_FLAG_OPEN_REPARSE_POINT, nullptr));
    Require(file.value != INVALID_HANDLE_VALUE && GetFileType(file.value) == FILE_TYPE_DISK);
    LARGE_INTEGER length{};
    Require(GetFileSizeEx(file.value, &length) && length.QuadPart > 0 && static_cast<std::uint64_t>(length.QuadPart) <= maximum);
    std::wstring finalPath(32768, L'\0');
    DWORD count = GetFinalPathNameByHandleW(file.value, finalPath.data(), static_cast<DWORD>(finalPath.size()), FILE_NAME_NORMALIZED);
    Require(count > 4 && count < finalPath.size());
    finalPath.resize(count);
    Require(finalPath.rfind(L"\\\\?\\", 0) == 0 && _wcsicmp(finalPath.substr(4).c_str(), path.c_str()) == 0);
    size = static_cast<std::uint64_t>(length.QuadPart);
    return file;
}

std::string Hash(HANDLE file) {
    BCRYPT_ALG_HANDLE algorithm = nullptr;
    BCRYPT_HASH_HANDLE hash = nullptr;
    Require(BCryptOpenAlgorithmProvider(&algorithm, BCRYPT_SHA256_ALGORITHM, nullptr, 0) == 0);
    try {
        Require(BCryptCreateHash(algorithm, &hash, nullptr, 0, nullptr, 0, 0) == 0);
        std::array<BYTE, 65536> buffer{};
        for (;;) {
            DWORD read = 0;
            Require(ReadFile(file, buffer.data(), static_cast<DWORD>(buffer.size()), &read, nullptr) != FALSE);
            if (!read) break;
            Require(BCryptHashData(hash, buffer.data(), read, 0) == 0);
        }
        std::array<BYTE, 32> digest{};
        Require(BCryptFinishHash(hash, digest.data(), static_cast<ULONG>(digest.size()), 0) == 0);
        constexpr char digits[] = "0123456789ABCDEF";
        std::string text;
        for (BYTE byte : digest) { text += digits[byte >> 4]; text += digits[byte & 15]; }
        BCryptDestroyHash(hash); BCryptCloseAlgorithmProvider(algorithm, 0);
        return text;
    } catch (...) {
        if (hash) BCryptDestroyHash(hash);
        BCryptCloseAlgorithmProvider(algorithm, 0);
        throw;
    }
}

void Identity(const std::wstring& expected) {
    Require(expected.rfind(L"S-1-5-21-", 0) == 0);
    PSID wanted = nullptr;
    Require(ConvertStringSidToSidW(expected.c_str(), &wanted) != FALSE);
    std::unique_ptr<void, decltype(&LocalFree)> cleanup(wanted, LocalFree);
    Handle token;
    Require(OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token.value) != FALSE);
    DWORD bytes = 0;
    GetTokenInformation(token.value, TokenUser, nullptr, 0, &bytes);
    Require(bytes > 0 && bytes <= 65536);
    std::vector<BYTE> user(bytes);
    Require(GetTokenInformation(token.value, TokenUser, user.data(), bytes, &bytes) != FALSE);
    Require(EqualSid(reinterpret_cast<const TOKEN_USER*>(user.data())->User.Sid, wanted) != FALSE);
    std::array<BYTE, SECURITY_MAX_SID_SIZE> admin{};
    DWORD count = static_cast<DWORD>(admin.size());
    BOOL member = TRUE;
    Require(CreateWellKnownSid(WinBuiltinAdministratorsSid, nullptr, admin.data(), &count) != FALSE);
    Require(CheckTokenMembership(nullptr, admin.data(), &member) && !member);
}

struct Pin { std::string digest; std::wstring relative; };
struct Manifest { std::wstring sid; std::vector<Pin> files; Handle file; };
Manifest ReadManifest(const std::wstring& root) {
    std::uint64_t size = 0;
    Manifest manifest;
    manifest.file = OpenPinned(root + L"\\launcher.sha256", 1048576, size);
    std::string text(static_cast<size_t>(size), '\0');
    DWORD read = 0;
    Require(ReadFile(manifest.file.value, text.data(), static_cast<DWORD>(text.size()), &read, nullptr) && read == text.size());
    Utf8(text);
    size_t offset = 0;
    auto line = [&]() {
        size_t end = text.find('\n', offset);
        Require(end != std::string::npos);
        std::string value = text.substr(offset, end - offset);
        if (!value.empty() && value.back() == '\r') value.pop_back();
        offset = end + 1;
        return value;
    };
    Require(line() == "ContextHub.BrokerLauncher.v1");
    std::string sid = line();
    Require(sid.rfind("SID ", 0) == 0 && sid.size() <= 256);
    manifest.sid = Utf8(sid.substr(4));
    Identity(manifest.sid);
    while (offset < text.size()) {
        std::string value = line();
        Require(value.size() > 66 && value.substr(64, 2) == "  " && manifest.files.size() < 4096);
        std::string digest = value.substr(0, 64);
        Require(digest.find_first_not_of("0123456789ABCDEF") == std::string::npos);
        std::wstring relative = Utf8(value.substr(66));
        Require(relative.front() != L'/' && relative.back() != L'/' && relative.find_first_of(L"\\:\"") == std::wstring::npos);
        size_t start = 0;
        for (;;) {
            size_t slash = relative.find(L'/', start);
            std::wstring part = relative.substr(start, slash == std::wstring::npos ? slash : slash - start);
            Require(!part.empty() && part != L"." && part != L".." && part.back() != L'.' && part.back() != L' ');
            if (slash == std::wstring::npos) break;
            start = slash + 1;
        }
        for (const auto& pin : manifest.files) Require(_wcsicmp(pin.relative.c_str(), relative.c_str()) != 0);
        manifest.files.push_back({digest, relative});
    }
    for (const wchar_t* needed : {L"runtime/pwsh.exe", L"runtime/pwsh.dll", L"runtime/hostfxr.dll", L"runtime/hostpolicy.dll",
        L"runtime/coreclr.dll", L"runtime/System.Management.Automation.dll", L"Invoke-EnrollmentBroker.ps1",
        L"EnrollmentAuthority.Broker.ps1", L"EnrollmentAuthority.Client.ps1", L"EnrollmentAuthority.Protocol.ps1",
        L"EnrollmentAuthority.sql", L"approved-profile.json", L"driver/Npgsql.dll",
        L"driver/Microsoft.Extensions.Logging.Abstractions.dll", L"driver/Microsoft.Extensions.DependencyInjection.Abstractions.dll",
        L"provider-ca.pem", L"authorized_keys", L"BrokerLauncher.exe"}) {
        Require(std::any_of(manifest.files.begin(), manifest.files.end(), [&](const Pin& pin) { return pin.relative == needed; }));
    }
    return manifest;
}

void CompleteTree(const std::wstring& directory, const std::wstring& relative, const Manifest& manifest, unsigned depth = 0) {
    Require(depth < 32);
    TrustedAcl(directory, false);
    WIN32_FIND_DATAW data{};
    HANDLE search = FindFirstFileW((directory + L"\\*").c_str(), &data);
    Require(search != INVALID_HANDLE_VALUE);
    struct FindCleanup { HANDLE handle; ~FindCleanup() { FindClose(handle); } } cleanup{search};
    for (;;) {
        std::wstring name = data.cFileName;
        if (name != L"." && name != L"..") {
            Require(!(data.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT));
            std::wstring path = relative + name;
            if (data.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) CompleteTree(directory + L"\\" + name, path + L"/", manifest, depth + 1);
            else if (path != L"launcher.sha256") {
                Require(std::any_of(manifest.files.begin(), manifest.files.end(), [&](const Pin& pin) { return pin.relative == path; }));
            }
        }
        if (FindNextFileW(search, &data)) continue;
        Require(GetLastError() == ERROR_NO_MORE_FILES);
        break;
    }
}

std::vector<wchar_t> Environment(const std::wstring& root) {
    std::wstring windows(32768, L'\0');
    UINT count = GetWindowsDirectoryW(windows.data(), static_cast<UINT>(windows.size()));
    Require(count > 3 && count < windows.size()); windows.resize(count);
    Handle token;
    Require(OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token.value) != FALSE);
    DWORD length = 32768;
    std::wstring profile(length, L'\0');
    Require(GetUserProfileDirectoryW(token.value, profile.data(), &length) != FALSE);
    profile.resize(wcslen(profile.c_str()));
    std::vector<std::wstring> values = {L"SystemRoot=" + windows, L"windir=" + windows,
        L"SystemDrive=" + windows.substr(0, 2), L"COMSPEC=" + windows + L"\\System32\\cmd.exe",
        L"PATH=" + root + L"\\runtime;" + windows + L"\\System32;" + windows,
        L"PSModulePath=" + root + L"\\runtime\\Modules", L"USERPROFILE=" + profile,
        L"APPDATA=" + profile + L"\\AppData\\Roaming", L"LOCALAPPDATA=" + profile + L"\\AppData\\Local",
        L"TEMP=" + profile + L"\\AppData\\Local\\Temp", L"TMP=" + profile + L"\\AppData\\Local\\Temp"};
    std::sort(values.begin(), values.end(), [](const auto& a, const auto& b) { return _wcsicmp(a.c_str(), b.c_str()) < 0; });
    std::vector<wchar_t> result;
    for (const auto& value : values) { result.insert(result.end(), value.begin(), value.end()); result.push_back(L'\0'); }
    result.push_back(L'\0');
    Require(result.size() < 32767);
    return result;
}

struct Reader {
    HANDLE pipe = nullptr;
    HANDLE overflow = nullptr;
    std::array<char, OutputLimit + 1> bytes{};
    DWORD size = 0;
    bool failed = false;
};
DWORD WINAPI ReadBounded(void* argument) {
    auto* reader = static_cast<Reader*>(argument);
    while (reader->size < reader->bytes.size()) {
        DWORD read = 0;
        if (!ReadFile(reader->pipe, reader->bytes.data() + reader->size,
            static_cast<DWORD>(reader->bytes.size()) - reader->size, &read, nullptr)) {
            if (GetLastError() != ERROR_BROKEN_PIPE) reader->failed = true;
            return 0;
        }
        if (!read) return 0;
        reader->size += read;
    }
    reader->failed = true;
    if (reader->overflow) SetEvent(reader->overflow);
    return 0;
}

struct Pump {
    Reader data;
    Handle thread;
    Pump(HANDLE pipe, HANDLE overflow) {
        data.pipe = pipe; data.overflow = overflow;
        thread.reset(CreateThread(nullptr, 0, ReadBounded, &data, 0, nullptr));
        Require(thread.value != nullptr);
    }
    Pump(const Pump&) = delete;
    Pump& operator=(const Pump&) = delete;
    ~Pump() {
        if (thread.value && WaitForSingleObject(thread.value, 0) != WAIT_OBJECT_0) {
            CancelSynchronousIo(thread.value);
            if (WaitForSingleObject(thread.value, 1000) != WAIT_OBJECT_0) ExitUnknown();
        }
    }
};

struct WriterPump {
    Writer data;
    Handle thread;
    WriterPump(HANDLE pipe, const char* bytes, DWORD length) : data{pipe, bytes, length} {
        thread.reset(CreateThread(nullptr, 0, WriteBounded, &data, 0, nullptr));
        Require(thread.value != nullptr);
    }
    WriterPump(const WriterPump&) = delete;
    WriterPump& operator=(const WriterPump&) = delete;
    ~WriterPump() {
        if (thread.value && WaitForSingleObject(thread.value, 0) != WAIT_OBJECT_0) {
            KillActiveJob();
            CancelSynchronousIo(thread.value);
            if (WaitForSingleObject(thread.value, 1000) != WAIT_OBJECT_0) ExitUnknown();
        }
    }
};

DWORD Remaining(ULONGLONG deadline) {
    ULONGLONG now = GetTickCount64();
    return now < deadline ? static_cast<DWORD>(deadline - now) : 0;
}

void Pipe(Handle& read, Handle& write) {
    SECURITY_ATTRIBUTES security{sizeof(SECURITY_ATTRIBUTES), nullptr, TRUE};
    Require(CreatePipe(&read.value, &write.value, &security, 8192) != FALSE);
}

int Run() {
    wchar_t original[2]{};
    SetLastError(ERROR_SUCCESS);
    DWORD originalLength = GetEnvironmentVariableW(L"SSH_ORIGINAL_COMMAND", original, 2);
    DWORD originalError = GetLastError();
    Require(originalLength == 0 && (originalError == ERROR_ENVVAR_NOT_FOUND || originalError == ERROR_SUCCESS));
    std::wstring root = Root();
    auto directories = LockAncestors(root);
    TrustedAcl(root, true);
    auto manifest = ReadManifest(root);
    CompleteTree(root, L"", manifest);
    Reader input;
    input.pipe = GetStdHandle(STD_INPUT_HANDLE);
    Handle inputThread(CreateThread(nullptr, 0, ReadBounded, &input, 0, nullptr));
    Require(inputThread.value != nullptr);
    if (WaitForSingleObject(inputThread.value, InputWait) != WAIT_OBJECT_0) {
        CancelSynchronousIo(inputThread.value);
        ExitUnknown();
    }
    Require(!input.failed && input.size > 0 && input.size <= InputLimit);
    Utf8(std::string(input.bytes.data(), input.size));
    std::vector<Handle> pins;
    std::uint64_t total = 0;
    for (const auto& pin : manifest.files) {
        std::wstring path = root + L"\\" + pin.relative;
        std::replace(path.begin(), path.end(), L'/', L'\\');
        size_t slash = path.find_last_of(L'\\');
        auto ancestors = LockAncestors(path.substr(0, slash));
        for (auto& handle : ancestors) pins.push_back(std::move(handle));
        std::uint64_t size = 0;
        Handle file = OpenPinned(path, HashLimit, size);
        total += size;
        Require(total <= HashLimit && Hash(file.value) == pin.digest);
        pins.push_back(std::move(file));
    }
    std::wstring executable = root + L"\\runtime\\pwsh.exe";
    std::wstring command = L"\"" + executable + L"\" -NoLogo -NoProfile -NonInteractive -File \"" + root + L"\\Invoke-EnrollmentBroker.ps1\"";
    auto environment = Environment(root);
    Handle inRead, inWrite, outRead, outWrite, errorRead, errorWrite;
    Pipe(inRead, inWrite); Pipe(outRead, outWrite); Pipe(errorRead, errorWrite);
    Require(SetHandleInformation(inWrite.value, HANDLE_FLAG_INHERIT, 0) != FALSE);
    Require(SetHandleInformation(outRead.value, HANDLE_FLAG_INHERIT, 0) != FALSE);
    Require(SetHandleInformation(errorRead.value, HANDLE_FLAG_INHERIT, 0) != FALSE);
    Handle job(CreateJobObjectW(nullptr, nullptr));
    Require(job.value != nullptr);
    ActiveJob = job.value;
    JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits{};
    limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
    Require(SetInformationJobObject(job.value, JobObjectExtendedLimitInformation, &limits, sizeof(limits)) != FALSE);
    SIZE_T attributeBytes = 0;
    InitializeProcThreadAttributeList(nullptr, 2, 0, &attributeBytes);
    Require(attributeBytes > 0);
    std::vector<BYTE> storage(attributeBytes);
    auto* attributes = reinterpret_cast<LPPROC_THREAD_ATTRIBUTE_LIST>(storage.data());
    Require(InitializeProcThreadAttributeList(attributes, 2, 0, &attributeBytes) != FALSE);
    struct AttributeCleanup { LPPROC_THREAD_ATTRIBUTE_LIST value; ~AttributeCleanup() { DeleteProcThreadAttributeList(value); } } cleanup{attributes};
    std::array<HANDLE, 3> inherited{inRead.value, outWrite.value, errorWrite.value};
    Require(UpdateProcThreadAttribute(attributes, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST, inherited.data(), sizeof(inherited), nullptr, nullptr) != FALSE);
    HANDLE jobValue = job.value;
    Require(UpdateProcThreadAttribute(attributes, 0, PROC_THREAD_ATTRIBUTE_JOB_LIST, &jobValue, sizeof(jobValue), nullptr, nullptr) != FALSE);
    STARTUPINFOEXW startup{};
    startup.StartupInfo.cb = sizeof(startup);
    startup.StartupInfo.dwFlags = STARTF_USESTDHANDLES;
    startup.StartupInfo.hStdInput = inRead.value;
    startup.StartupInfo.hStdOutput = outWrite.value;
    startup.StartupInfo.hStdError = errorWrite.value;
    startup.lpAttributeList = attributes;
    PROCESS_INFORMATION process{};
    ULONGLONG deadline = GetTickCount64() + ChildWait;
    Require(CreateProcessW(executable.c_str(), command.data(), nullptr, nullptr, TRUE,
        CREATE_UNICODE_ENVIRONMENT | EXTENDED_STARTUPINFO_PRESENT | CREATE_NO_WINDOW,
        environment.data(), root.c_str(), &startup.StartupInfo, &process) != FALSE);
    Handle child(process.hProcess), childThread(process.hThread);
    inRead.reset(); outWrite.reset(); errorWrite.reset();
    Handle overflow(CreateEventW(nullptr, TRUE, FALSE, nullptr));
    Require(overflow.value != nullptr);
    Pump output(outRead.value, overflow.value), errors(errorRead.value, overflow.value);
    WriterPump writer(inWrite.value, input.bytes.data(), input.size);
    std::array<HANDLE, 3> writing{writer.thread.value, child.value, overflow.value};
    Require(WaitForMultipleObjects(static_cast<DWORD>(writing.size()), writing.data(), FALSE, Remaining(deadline)) == WAIT_OBJECT_0);
    Require(!writer.data.failed);
    inWrite.reset();
    std::array<HANDLE, 2> waited{child.value, overflow.value};
    DWORD wait = WaitForMultipleObjects(static_cast<DWORD>(waited.size()), waited.data(), FALSE, Remaining(deadline));
    DWORD exitCode = 1;
    bool success = wait == WAIT_OBJECT_0 && GetExitCodeProcess(child.value, &exitCode) && exitCode <= 1;
    job.reset(); // Includes grandchildren that retain redirected output handles.
    std::array<HANDLE, 2> readers{output.thread.value, errors.thread.value};
    if (WaitForMultipleObjects(static_cast<DWORD>(readers.size()), readers.data(), TRUE, Remaining(deadline)) != WAIT_OBJECT_0) {
        CancelSynchronousIo(output.thread.value); CancelSynchronousIo(errors.thread.value);
        ExitUnknown();
    }
    Require(success && !output.data.failed && !errors.data.failed && errors.data.size == 0 && output.data.size > 1 && output.data.size <= OutputLimit);
    std::string response(output.data.bytes.data(), output.data.size);
    Utf8(response);
    while (!response.empty() && (response.back() == '\r' || response.back() == '\n')) response.pop_back();
    Require(response.size() > 1 && response.front() == '{' && response.back() == '}' && response.find_first_of("\r\n") == std::string::npos);
    if (!Emit(output.data.bytes.data(), output.data.size, std::min<DWORD>(1000, Remaining(deadline)))) return 1;
    return static_cast<int>(exitCode);
}
} // namespace

int wmain(int argc, wchar_t**) {
    SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX | SEM_NOOPENFILEERRORBOX);
    try { Require(argc == 1); return Run(); }
    catch (...) { Emit(Unknown, static_cast<DWORD>(sizeof(Unknown) - 1)); return 1; }
}
