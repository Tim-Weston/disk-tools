"""tkinter GUI for WinRescue.

Keyboard-navigable (Tab/Enter) because it is typically driven over a VM
console.  Every destructive action confirms first; password dialogs offer a
blank-password option and a show/hide toggle.  The install scan runs on a
background thread so it never blocks the Tk event loop.
"""

from __future__ import annotations

import os
import sys
import threading
import tkinter as tk
from datetime import datetime
from tkinter import filedialog, messagebox, simpledialog, ttk
from typing import List, Optional

from . import actions, sam as sam_mod
from .backup import is_backup_dir
from .install import Install, find_installs


def _now() -> str:
    return datetime.now().strftime("%H:%M:%S")


class WinRescueApp:
    def __init__(self, root: tk.Tk):
        self.root = root
        root.title("WinRescue — offline account recovery")
        # Sizes below are for an ordinary 96 dpi screen; on a high-resolution screen (WinPE reports the real dpi)
        # the window, columns and rows are made bigger by the same amount as the text.
        self.zoom = _zoom(root)
        root.geometry("%dx%d" % (int(820 * self.zoom), int(600 * self.zoom)))
        if self.zoom != 1.0:
            ttk.Style(root).configure("Treeview", rowheight=int(20 * self.zoom))

        self.installs: List[Install] = []
        self.users: List[sam_mod.User] = []
        self.current: Optional[Install] = None

        self._build_ui()
        self.root.after(10, self.refresh_installs)
        self.root.after(250, self._grab_focus)

    def _grab_focus(self) -> None:
        """Force keyboard focus onto the main window (WinPE's shell does not
        hand the Tk window focus automatically)."""
        try:
            self.root.lift()
            self.root.focus_force()
        except tk.TclError:
            pass

    def _focus(self) -> None:
        """Best-effort focus before showing a modal dialog."""
        try:
            self.root.lift()
            self.root.focus_force()
        except tk.TclError:
            pass

    # -- UI construction ----------------------------------------------------
    def _build_ui(self) -> None:
        # Top: install selector.
        top = ttk.Frame(self.root, padding=(8, 6))
        top.pack(fill="x")
        ttk.Label(top, text="Installation:").pack(side="left")
        self.install_var = tk.StringVar()
        self.install_combo = ttk.Combobox(
            top, textvariable=self.install_var, state="readonly", width=46
        )
        self.install_combo.pack(side="left", padx=(6, 4))
        self.install_combo.bind("<<ComboboxSelected>>", self._on_install_selected)
        ttk.Button(top, text="Refresh", command=self.refresh_installs).pack(side="left", padx=4)
        self.info_label = ttk.Label(top, text="", foreground="#444")
        self.info_label.pack(side="left", padx=10)

        # Middle: account table + action buttons.
        mid = ttk.Frame(self.root, padding=(8, 4))
        mid.pack(fill="both", expand=True)

        cols = ("username", "rid", "admin", "status", "msa")
        self.tree = ttk.Treeview(mid, columns=cols, show="headings", selectmode="browse")
        self.tree.heading("username", text="Username")
        self.tree.heading("rid", text="RID")
        self.tree.heading("admin", text="Admin")
        self.tree.heading("status", text="Status")
        self.tree.heading("msa", text="MSA")
        for c, w in (("username", 180), ("rid", 70), ("admin", 60), ("status", 160), ("msa", 60)):
            self.tree.column(c, width=int(w * self.zoom), anchor="w")
        self.tree.pack(side="left", fill="both", expand=True)
        self.tree.bind("<Return>", lambda e: self.reset_password())

        btns = ttk.Frame(mid, padding=(8, 0))
        btns.pack(side="right", fill="y")
        ttk.Button(btns, text="Reset Password...", command=self.reset_password).pack(fill="x", pady=2)
        ttk.Button(btns, text="Unlock", command=self.unlock).pack(fill="x", pady=2)
        ttk.Button(btns, text="Enable / Disable", command=self.toggle_enabled).pack(fill="x", pady=2)
        ttk.Button(btns, text="Promote to Admin", command=self.promote).pack(fill="x", pady=2)
        ttk.Button(btns, text="Convert MSA to Local", command=self.convert_msa).pack(fill="x", pady=2)
        ttk.Button(btns, text="Create Admin Account...", command=self.create_admin).pack(fill="x", pady=2)
        ttk.Separator(btns).pack(fill="x", pady=6)
        ttk.Button(btns, text="Backup Now", command=self.backup_now).pack(fill="x", pady=2)
        ttk.Button(btns, text="Restore from Backup...", command=self.restore_backup).pack(fill="x", pady=2)

        # Bottom: activity log.
        bottom = ttk.Frame(self.root, padding=(8, 4))
        bottom.pack(fill="both", expand=False)
        ttk.Label(bottom, text="Activity log:").pack(anchor="w")
        self.log_text = tk.Text(bottom, height=9, state="disabled", wrap="word")
        self.log_text.pack(fill="x", side="left", expand=True)
        scroll = ttk.Scrollbar(bottom, command=self.log_text.yview)
        scroll.pack(side="right", fill="y")
        self.log_text.configure(yscrollcommand=scroll.set)

    # -- logging ------------------------------------------------------------
    def log(self, msg: str) -> None:
        self.log_text.configure(state="normal")
        self.log_text.insert("end", "[%s] %s\n" % (_now(), msg))
        self.log_text.see("end")
        self.log_text.configure(state="disabled")

    # -- install / account loading ------------------------------------------
    def refresh_installs(self) -> None:
        self.log("Scanning for Windows installations...")

        def worker():
            try:
                installs = find_installs()
                err = None
            except Exception as exc:
                installs = []
                err = str(exc)
            self.root.after(0, lambda: self._on_installs_found(installs, err))

        threading.Thread(target=worker, daemon=True).start()

    def _on_installs_found(self, installs, err) -> None:
        self.installs = installs
        if err:
            self.log("install scan error: %s" % err)

        labels = []
        for inst in self.installs:
            lbl = inst.root
            if inst.edition:
                lbl += "  (%s %s)" % (inst.edition, inst.build)
            if inst.warning:
                lbl += "  [%s]" % inst.warning
            labels.append(lbl)
        self.install_combo["values"] = labels

        if self.installs:
            self.install_combo.current(0)
            self._load_install(self.installs[0])
        else:
            self.install_var.set("")
            self.info_label.config(text="No Windows installation found.")
            self.tree.delete(*self.tree.get_children())
            self.log("No Windows installation found. Click Refresh to rescan.")
            messagebox.showwarning(
                "No installation found",
                "No Windows installation was detected.\n\n"
                "In WinPE, drive letters can shift — the Windows volume may be "
                "unmounted or BitLocker-locked. Check Disk Management and rescan.",
            )

    def _on_install_selected(self, _event=None) -> None:
        idx = self.install_combo.current()
        if 0 <= idx < len(self.installs):
            self._load_install(self.installs[idx])

    def _load_install(self, install: Install) -> None:
        self.current = install
        self.info_label.config(
            text="%s %s" % (install.edition, install.build) if install.edition else install.root
        )
        self.tree.delete(*self.tree.get_children())
        self.users = []

        if install.unreadable:
            self.log("Volume %s is unreadable (%s); cannot read SAM." % (install.root, install.warning))
            return

        sam = None
        software = None
        try:
            from .registry import load_hive
            sam = load_hive(install.sam_path, writable=False)
            if os.path.isfile(install.software_path):
                software = load_hive(install.software_path, writable=False)
            self.users = sam_mod.list_users(sam, software)
        except Exception as exc:
            self.log("failed to load accounts: %s" % exc)
            return
        finally:
            for b in (sam, software):
                if b is not None:
                    try:
                        b.close()
                    except Exception:
                        pass

        for u in self.users:
            status = []
            if u.disabled:
                status.append("Disabled")
            if u.locked:
                status.append("Locked")
            if not status:
                status.append("Enabled")
            self.tree.insert(
                "",
                "end",
                iid=str(u.rid),
                values=(u.name, u.rid, "yes" if u.is_admin else "no",
                        ",".join(status), "yes" if u.msa_linked else "no"),
            )
        self.log("Loaded %d account(s) from %s" % (len(self.users), install.root))

    # -- selection helpers ---------------------------------------------------
    def _selected(self) -> Optional[sam_mod.User]:
        self._focus()
        sel = self.tree.selection()
        if not sel:
            messagebox.showinfo("No selection", "Select an account first.")
            return None
        rid = int(sel[0])
        for u in self.users:
            if u.rid == rid:
                return u
        return None

    def _require_install(self) -> Optional[Install]:
        self._focus()
        if self.current is None or self.current.unreadable:
            messagebox.showerror("No install", "No writable installation selected.")
            return None
        return self.current

    def _apply(self, result: actions.Result) -> None:
        self._focus()
        for m in result.messages:
            self.log(m)
        if result.ok:
            messagebox.showinfo("Done", "\n".join(result.messages) or "OK")
            if self.current is not None:
                self._load_install(self.current)
        else:
            messagebox.showerror("Error", "\n".join(result.messages))

    # -- actions ------------------------------------------------------------
    def reset_password(self) -> None:
        install = self._require_install()
        user = self._selected()
        if install is None or user is None:
            return
        pw = PasswordDialog(self.root, title="Reset Password",
                            prompt="New password for %s (empty = blank password):" % user.name)
        if pw.result is None:
            return
        password = pw.result
        self._focus()
        if not messagebox.askyesno(
            "Confirm",
            "Reset the password for %s?\n\nThis writes a new NT hash into SAM." % user.name,
        ):
            return
        self._apply(actions.reset_password(install, user.name, password))

    def unlock(self) -> None:
        install = self._require_install()
        user = self._selected()
        if install is None or user is None:
            return
        if not messagebox.askyesno("Confirm", "Unlock account %s?" % user.name):
            return
        self._apply(actions.unlock_account(install, user.name))

    def toggle_enabled(self) -> None:
        install = self._require_install()
        user = self._selected()
        if install is None or user is None:
            return
        enable = user.disabled
        verb = "Enable" if enable else "Disable"
        if not messagebox.askyesno("Confirm", "%s account %s?" % (verb, user.name)):
            return
        self._apply(actions.set_account_enabled(install, user.name, enable))

    def promote(self) -> None:
        install = self._require_install()
        user = self._selected()
        if install is None or user is None:
            return
        if not messagebox.askyesno(
            "Confirm", "Add %s to the local Administrators group?" % user.name
        ):
            return
        self._apply(actions.promote_account(install, user.name))

    def convert_msa(self) -> None:
        install = self._require_install()
        user = self._selected()
        if install is None or user is None:
            return
        if not user.msa_linked:
            if not messagebox.askyesno(
                "Not MSA-linked",
                "Account %r does not appear to be Microsoft-account linked.\n\n"
                "Convert it to a local account anyway?" % user.name,
            ):
                return
        pw = PasswordDialog(self.root, title="New local password",
                            prompt="New local password for %s (empty = blank):" % user.name)
        if pw.result is None:
            return
        password = pw.result
        self._focus()
        if not messagebox.askyesno(
            "Confirm",
            "Convert %s to a local account?\n\n"
            "This sets a new local password, removes the Microsoft-account link "
            "while preserving the SID, profile and ProfileList entry. DPAPI "
            "secrets tied to the old password will stop decrypting." % user.name,
        ):
            return
        self._apply(actions.convert_account(install, user.name, password, force=True))

    def create_admin(self) -> None:
        install = self._require_install()
        if install is None:
            return
        self._focus()
        name = simpledialog.askstring("New account", "Username for the new admin:", parent=self.root)
        if not name:
            return
        pw = PasswordDialog(self.root, title="Set password",
                            prompt="Password for %s (empty = blank):" % name)
        if pw.result is None:
            return
        self._focus()
        if not messagebox.askyesno("Confirm", "Create local admin account %r?" % name):
            return
        self._apply(actions.create_admin(install, name, pw.result))

    def backup_now(self) -> None:
        install = self._require_install()
        if install is None:
            return
        result = actions.backup_now(install)
        self._apply(result)

    def restore_backup(self) -> None:
        install = self._require_install()
        if install is None:
            return
        self._focus()
        backup_dir = filedialog.askdirectory(
            title="Select a WinRescueBackup-* directory", parent=self.root
        )
        if not backup_dir:
            return
        if not is_backup_dir(backup_dir):
            self._focus()
            messagebox.showerror(
                "Not a backup", "The selected directory is not a WinRescue backup."
            )
            return
        self._focus()
        if not messagebox.askyesno(
            "Confirm",
            "Restore hive files from %s?\n\n"
            "A pre-restore backup of the current hives will be taken, then the "
            "files will be replaced." % backup_dir,
        ):
            return
        self._apply(actions.restore_backup(install, backup_dir))


class PasswordDialog(simpledialog.Dialog):
    """Password prompt with a blank-password option and show/hide toggle."""

    def __init__(self, parent, title=None, prompt="Password:"):
        self.prompt = prompt
        self._show = False
        self.result: Optional[str] = None
        super().__init__(parent, title)

    def body(self, master):
        ttk.Label(master, text=self.prompt).grid(row=0, column=0, columnspan=2, sticky="w")
        self.entry = ttk.Entry(master, show="*", width=32)
        self.entry.grid(row=1, column=0, sticky="we", padx=(0, 4))
        self.entry.bind("<Return>", lambda e: self.ok())
        self.show_btn = ttk.Button(master, text="Show", width=6, command=self._toggle_show)
        self.show_btn.grid(row=1, column=1)
        self.blank_var = tk.BooleanVar(value=False)
        ttk.Checkbutton(master, text="Blank password (remove password)",
                        variable=self.blank_var).grid(row=2, column=0, columnspan=2, sticky="w")
        # WinPE does not hand keyboard focus to Tk dialogs automatically.
        self.after(10, lambda: self._force_focus())
        return self.entry

    def _force_focus(self):
        try:
            self.focus_force()
            self.entry.focus_force()
        except tk.TclError:
            pass

    def _toggle_show(self):
        self._show = not self._show
        self.entry.configure(show="" if self._show else "*")
        self.show_btn.configure(text="Hide" if self._show else "Show")

    def validate(self):
        if self.blank_var.get():
            self.result = ""
        else:
            self.result = self.entry.get()
        return True


def _zoom(root) -> float:
    """How much bigger than designed to draw: 1.0 at 96 dpi, in quarter steps, never more than fits the screen.
    WINRESCUE_ZOOM overrides it. Also sets Tk's own scaling so point-size fonts follow."""
    import os
    try:
        forced = os.environ.get("WINRESCUE_ZOOM")
        z = float(forced) if forced else root.winfo_fpixels("1i") / 96.0
        z = round(z * 4) / 4.0
        most = min(root.winfo_screenwidth() / 840.0, root.winfo_screenheight() / 660.0)
        z = max(1.0, min(z, int(most * 4) / 4.0, 3.0))
        root.tk.call("tk", "scaling", z * 96.0 / 72.0)
        return z
    except (tk.TclError, ValueError):
        return 1.0


def run_gui() -> int:
    root = tk.Tk()
    try:
        WinRescueApp(root)
        root.update_idletasks()
        root.focus_force()
        root.mainloop()
    except tk.TclError as exc:
        print("GUI error: %s" % exc, file=sys.stderr)
        return 1
    return 0
