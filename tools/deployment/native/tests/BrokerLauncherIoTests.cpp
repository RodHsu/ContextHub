// Exercises production I/O primitives against genuinely unread anonymous pipes.
// This separate test binary is never installed or enrolled.
#define wmain BrokerLauncherProductionMain
#include "../BrokerLauncher.cpp"
#undef wmain

int wmain(int argc, wchar_t** argv) {
    SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX);
    try {
        Require(argc == 2);
        Handle read, write;
        Pipe(read, write);
        std::vector<char> data(8 * 1024 * 1024, 'x');
        WriterPump blocked(write.value, data.data(), static_cast<DWORD>(data.size()));
        Require(WaitForSingleObject(blocked.thread.value, 100) == WAIT_TIMEOUT);
        if (wcscmp(argv[1], L"cancel-writer") == 0) {
            ULONGLONG deadline = GetTickCount64() + 100;
            Require(WaitForSingleObject(blocked.thread.value, Remaining(deadline)) == WAIT_TIMEOUT);
            CancelSynchronousIo(blocked.thread.value);
            Require(WaitForSingleObject(blocked.thread.value, 1000) == WAIT_OBJECT_0 && blocked.data.failed);
            return 0;
        }
        Require(wcscmp(argv[1], L"blocked-emit") == 0);
        HANDLE previous = GetStdHandle(STD_OUTPUT_HANDLE);
        Require(SetStdHandle(STD_OUTPUT_HANDLE, write.value) != FALSE);
        bool sent = Emit("test", 4, 100);
        // Emit may end the process with code 1 if the OS cannot cancel the queued write.
        SetStdHandle(STD_OUTPUT_HANDLE, previous);
        CancelSynchronousIo(blocked.thread.value);
        Require(WaitForSingleObject(blocked.thread.value, 1000) == WAIT_OBJECT_0);
        return sent ? 9 : 1;
    } catch (...) { return 9; }
}
