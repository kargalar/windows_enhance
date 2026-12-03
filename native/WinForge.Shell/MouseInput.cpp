#include <windows.h>
#include <atomic>

namespace {
// Low-level mouse callbacks run on the installing thread. A retiring hook and
// its replacement may briefly coexist, each with its own routes and callback.
thread_local HOOKPROC route;
thread_local LONG* messages;

LRESULT CALLBACK Filter(int code, WPARAM message, LPARAM data) {
    if (code == HC_ACTION && message >= WM_MOUSEMOVE && message <= WM_MOUSEHWHEEL) {
        auto bit = 1L << (message - WM_MOUSEMOVE);
        if (std::atomic_ref<LONG>(*messages).load(std::memory_order_acquire) & bit)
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
