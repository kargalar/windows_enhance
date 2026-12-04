#include <windows.h>
#include <atomic>

namespace {
// Keep this layout in sync with MouseInputHook: 15 bits per route, then the fullscreen flag.
constexpr int messageCount = WM_MOUSEHWHEEL - WM_MOUSEMOVE + 1;
constexpr LONG fullscreenBit = 1L << (2 * messageCount);
constexpr UINT refreshHookMessage = WM_APP + 1;
using RefreshHookProc = BOOL (CALLBACK*)(DWORD threadId);

// Low-level mouse callbacks run on the installing thread. A retiring hook and
// its replacement may briefly coexist, each with its own routes and callback.
thread_local HOOKPROC route;
thread_local LONG* messages;

LRESULT CALLBACK Filter(int code, WPARAM message, LPARAM data) {
    if (code == HC_ACTION && message >= WM_MOUSEMOVE && message <= WM_MOUSEHWHEEL) {
        auto bit = 1L << (message - WM_MOUSEMOVE);
        auto mask = std::atomic_ref<LONG>(*messages).load(std::memory_order_acquire);
        if (mask & fullscreenBit) mask >>= messageCount;
        if (mask & bit)
            return route(code, message, data);
    }
    return CallNextHookEx(nullptr, code, message, data);
}
}

extern "C" HHOOK WINAPI InstallMouseInputFilter(HOOKPROC callback, LONG* mask) {
    HMODULE module{};
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
            reinterpret_cast<LPCWSTR>(&Filter), &module)) return nullptr;
    route = callback;
    messages = mask;
    return SetWindowsHookExW(WH_MOUSE_LL, Filter, module, 0);
}

extern "C" BOOL WINAPI RunMouseInputMessageLoop(RefreshHookProc refreshHook) {
    MSG message{};
    // Create the thread queue before publishing its ID to the managed owner.
    PeekMessageW(&message, nullptr, 0, 0, PM_NOREMOVE);
    const auto threadId = GetCurrentThreadId();
    if (!refreshHook(threadId)) return TRUE;

    // Keep idle input delivery and the native filter independent of the CLR and WPF.
    for (;;) {
        const auto result = GetMessageW(&message, nullptr, 0, 0);
        if (result <= 0) return result == 0;
        if (!message.hwnd && message.message == refreshHookMessage) {
            if (!refreshHook(threadId)) return TRUE;
        } else {
            DispatchMessageW(&message);
        }
    }
}

extern "C" BOOL WINAPI WakeMouseInputMessageLoop(DWORD threadId) {
    return PostThreadMessageW(threadId, refreshHookMessage, 0, 0);
}
