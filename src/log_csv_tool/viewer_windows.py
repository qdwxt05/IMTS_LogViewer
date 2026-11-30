"""Windows Explorer file drops for an already-created Tk top-level window."""
from __future__ import annotations

import ctypes as c
from ctypes import wintypes as w

WM_DROPFILES = 0x0233
GWLP_WNDPROC = -4
GA_ROOT = 2


class FileDrop:
    def __init__(self, window, on_drop):
        window.update_idletasks()
        self.window, self.on_drop = window, on_drop
        self.pending = set()
        user = c.WinDLL('user32', use_last_error=True)
        shell = c.WinDLL('shell32', use_last_error=True)

        def api(dll, name, result, *args):
            fn = getattr(dll, name)
            fn.argtypes, fn.restype = args, result
            return fn

        lparam, wparam = c.c_ssize_t, c.c_size_t
        callback_type = c.WINFUNCTYPE(lparam, w.HWND, w.UINT, wparam, lparam)
        ancestor = api(user, 'GetAncestor', w.HWND, w.HWND, w.UINT)
        length = c.sizeof(c.c_void_p)
        self.set_proc = api(user, 'SetWindowLongPtrW' if length == 8 else 'SetWindowLongW',
                            c.c_void_p, w.HWND, c.c_int, c.c_void_p)
        self.call_proc = api(user, 'CallWindowProcW', lparam, c.c_void_p, w.HWND, w.UINT, wparam, lparam)
        self.accept = api(shell, 'DragAcceptFiles', None, w.HWND, w.BOOL)
        self.query = api(shell, 'DragQueryFileW', w.UINT, w.HANDLE, w.UINT, w.LPWSTR, w.UINT)
        self.finish = api(shell, 'DragFinish', None, w.HANDLE)
        hwnd = window.winfo_id()
        self.hwnd = ancestor(hwnd, GA_ROOT) or hwnd
        self.callback = callback_type(self.dispatch)
        c.set_last_error(0)
        self.original = self.set_proc(self.hwnd, GWLP_WNDPROC, c.cast(self.callback, c.c_void_p))
        if not self.original:
            raise c.WinError(c.get_last_error())
        self.accept(self.hwnd, True)

    def dispatch(self, hwnd, msg, wp, lp):
        if msg != WM_DROPFILES:
            return self.call_proc(self.original, hwnd, msg, wp, lp)
        paths = ()
        try:
            if self.query(wp, 0xffffffff, None, 0) == 1:
                size = self.query(wp, 0, None, 0)
                if size:
                    buf = c.create_unicode_buffer(size + 1)
                    if self.query(wp, 0, buf, len(buf)) == size:
                        paths = (buf.value,)
        finally:
            self.finish(wp)
        def deliver():
            self.pending.discard(token)
            self.on_drop(paths)
        token = self.window.after_idle(deliver)
        self.pending.add(token)
        return 0

    def close(self):
        if self.original:
            self.accept(self.hwnd, False)
            self.set_proc(self.hwnd, GWLP_WNDPROC, self.original)
            self.original = None
        for token in self.pending:
            self.window.after_cancel(token)
        self.pending.clear()
