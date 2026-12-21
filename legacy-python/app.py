"""
RL Career Doctor - Modern Bilingual (EN / AR) Desktop GUI
Pure Python standard-library Tkinter dark UI (zero external dependencies).
"""

from __future__ import annotations

import threading
import tkinter as tk
from tkinter import messagebox, ttk
from typing import List

from doctor_core import APP_VERSION, CheckResult, RLCareerDoctor


# Modern Dark Palette (matches RL Career Hub dark neon vibe)
COLORS = {
    "bg": "#0B0D17",
    "surface": "#141829",
    "surface_alt": "#1A1F36",
    "border": "#262D4A",
    "text": "#EEF2FF",
    "muted": "#94A3B8",
    "accent": "#00D4FF",
    "purple": "#9D4EDD",
    "ok": "#22C55E",
    "ok_bg": "#11291D",
    "warn": "#F59E0B",
    "warn_bg": "#2B2111",
    "error": "#EF4444",
    "error_bg": "#2E1318",
    "btn_primary": "#00B4D8",
    "btn_primary_hover": "#0096C7",
    "btn_fix": "#7B2CBF",
    "btn_fix_hover": "#9D4EDD",
    "btn_neutral": "#232A45",
    "btn_neutral_hover": "#313A5E",
}

STRINGS = {
    "ar": {
        "title": "RL Career Doctor — أداة الفحص والإصلاح التلقائي",
        "subtitle": "فحص وإصلاح مشاكل RL Career Hub مع Epic (eglv2) و BakkesMod و RLBot v5 بضغطة زر",
        "scan_btn": "فحص الآن (قراءة فقط)",
        "fix_all_btn": "إصلاح كل المشاكل تلقائياً",
        "backup_btn": "نسخ احتياطي للمسيرة",
        "copy_btn": "نسخ تقرير ديسكورد",
        "lang_btn": "English",
        "scanning": "جاري فحص النظام والإعدادات بدون تعديل أي ملف...",
        "ready": "جاهز — اضغط «فحص الآن» لفحص جهازك بأمان.",
        "summary_tpl": "النتيجة:  ✅ {ok} سليم   |   ⚠️ {warn} تنبيه   |   ❌ {err} خطأ",
        "status_ok": "سليم",
        "status_warn": "تنبيه",
        "status_err": "خطأ",
        "log_title": "سجل العمليات (Live Log)",
        "copied_title": "تم النسخ",
        "copied_msg": "تم نسخ تقرير التشخيص (مع إخفاء اسم المستخدم والبيانات الحساسة) — جاهز للصق في ديسكورد!",
        "backup_title": "النسخ الاحتياطي",
        "confirm_fix_title": "تأكيد الإصلاح التلقائي",
        "confirm_fix_msg": "سيتم إصلاح {count} مشكلة مكتشفة فقط، مع حفظ نسخة احتياطية من ملفات الإعدادات قبل أي تعديل.\nهل تريد المتابعة؟",
        "no_fixable": "كل الفحوصات القابلة للإصلاح سليمة بالفعل!",
        "fix_done": "انتهى الإصلاح التلقائي، وجاري إعادة الفحص للتحقق...",
    },
    "en": {
        "title": "RL Career Doctor — Diagnostics & Auto-Fixer",
        "subtitle": "One-click diagnostics & safe repair for RL Career Hub, Epic (eglv2), BakkesMod & RLBot v5",
        "scan_btn": "Scan Now (Read-Only)",
        "fix_all_btn": "Auto-Fix All Issues",
        "backup_btn": "Backup Career Saves",
        "copy_btn": "Copy Discord Report",
        "lang_btn": "العربية",
        "scanning": "Scanning system & configs (read-only, no files modified)...",
        "ready": "Ready — Click 'Scan Now' to inspect your setup safely.",
        "summary_tpl": "Result:  OK {ok}   |   WARN {warn}   |   FAIL {err}",
        "status_ok": "OK",
        "status_warn": "WARN",
        "status_err": "FAIL",
        "log_title": "Activity Log",
        "copied_title": "Copied",
        "copied_msg": "Anonymized diagnostic report copied to clipboard — safe to paste in Discord support!",
        "backup_title": "Career Saves Backup",
        "confirm_fix_title": "Confirm Auto-Fix",
        "confirm_fix_msg": "This will repair {count} detected issue(s) and automatically back up config files first.\nProceed?",
        "no_fixable": "All automatically fixable checks are already healthy!",
        "fix_done": "Auto-fix completed — re-scanning to verify...",
    },
}


class HoverButton(tk.Button):
    def __init__(self, master, bg, hover_bg, fg=COLORS["text"], **kwargs):
        super().__init__(
            master,
            bg=bg,
            fg=fg,
            activebackground=hover_bg,
            activeforeground=fg,
            relief="flat",
            bd=0,
            cursor="hand2",
            padx=14,
            pady=8,
            font=("Segoe UI Semibold", 10),
            **kwargs,
        )
        self._bg = bg
        self._hover_bg = hover_bg
        self.bind("<Enter>", lambda _e: self.config(bg=self._hover_bg) if self["state"] == "normal" else None)
        self.bind("<Leave>", lambda _e: self.config(bg=self._bg))


class DoctorApp(tk.Tk):
    def __init__(self):
        super().__init__()
        self.doctor = RLCareerDoctor()
        self.lang = "ar"
        self.busy = False

        self.title(f"RL Career Doctor v{APP_VERSION}")
        self.geometry("920x740")
        self.minsize(800, 620)
        self.configure(bg=COLORS["bg"])

        self._configure_ttk()
        self._build_ui()
        self._apply_language()

        # Run initial read-only scan automatically on startup
        self.after(200, self.start_scan)

    def _configure_ttk(self):
        style = ttk.Style(self)
        try:
            style.theme_use("clam")
        except Exception:
            pass
        style.configure(
            "Dark.Vertical.TScrollbar",
            gripcount=0,
            background=COLORS["surface_alt"],
            darkcolor=COLORS["surface_alt"],
            lightcolor=COLORS["surface_alt"],
            troughcolor=COLORS["bg"],
            bordercolor=COLORS["bg"],
            arrowcolor=COLORS["muted"],
        )

    def _build_ui(self):
        # Top Accent Bar
        tk.Frame(self, bg=COLORS["accent"], height=3).pack(fill="x", side="top")

        # Header
        header = tk.Frame(self, bg=COLORS["surface"], padx=22, pady=16)
        header.pack(fill="x")

        header_top = tk.Frame(header, bg=COLORS["surface"])
        header_top.pack(fill="x")

        self.lbl_title = tk.Label(
            header_top,
            text="",
            bg=COLORS["surface"],
            fg=COLORS["text"],
            font=("Segoe UI Bold", 15),
        )
        self.lbl_title.pack(side="left")

        self.btn_lang = HoverButton(
            header_top,
            text="English",
            bg=COLORS["btn_neutral"],
            hover_bg=COLORS["btn_neutral_hover"],
            command=self.toggle_language,
        )
        self.btn_lang.pack(side="right")

        self.lbl_subtitle = tk.Label(
            header,
            text="",
            bg=COLORS["surface"],
            fg=COLORS["muted"],
            font=("Segoe UI", 10),
            anchor="w",
        )
        self.lbl_subtitle.pack(fill="x", pady=(4, 0))

        # Action Toolbar
        toolbar = tk.Frame(self, bg=COLORS["bg"], padx=22, pady=12)
        toolbar.pack(fill="x")

        self.btn_scan = HoverButton(
            toolbar,
            text="",
            bg=COLORS["btn_primary"],
            hover_bg=COLORS["btn_primary_hover"],
            fg="#051018",
            command=self.start_scan,
        )
        self.btn_scan.pack(side="left", padx=(0, 8))

        self.btn_fix_all = HoverButton(
            toolbar,
            text="",
            bg=COLORS["btn_fix"],
            hover_bg=COLORS["btn_fix_hover"],
            command=self.start_fix_all,
        )
        self.btn_fix_all.pack(side="left", padx=(0, 8))

        self.btn_backup = HoverButton(
            toolbar,
            text="",
            bg=COLORS["btn_neutral"],
            hover_bg=COLORS["btn_neutral_hover"],
            command=self.run_backup,
        )
        self.btn_backup.pack(side="left", padx=(0, 8))

        self.btn_copy = HoverButton(
            toolbar,
            text="",
            bg=COLORS["btn_neutral"],
            hover_bg=COLORS["btn_neutral_hover"],
            command=self.copy_discord_report,
        )
        self.btn_copy.pack(side="right")

        # Status Summary Banner
        self.status_bar = tk.Frame(self, bg=COLORS["surface_alt"], padx=18, pady=9, highlightbackground=COLORS["border"], highlightthickness=1)
        self.status_bar.pack(fill="x", padx=22, pady=(0, 10))

        self.lbl_status = tk.Label(
            self.status_bar,
            text="",
            bg=COLORS["surface_alt"],
            fg=COLORS["accent"],
            font=("Segoe UI Semibold", 10),
        )
        self.lbl_status.pack(side="left")

        # Scrollable Check Cards Container
        cards_outer = tk.Frame(self, bg=COLORS["bg"])
        cards_outer.pack(fill="both", expand=True, padx=22, pady=(0, 10))

        self.canvas = tk.Canvas(cards_outer, bg=COLORS["bg"], highlightthickness=0, bd=0)
        scrollbar = ttk.Scrollbar(cards_outer, orient="vertical", command=self.canvas.yview, style="Dark.Vertical.TScrollbar")
        self.cards_frame = tk.Frame(self.canvas, bg=COLORS["bg"])

        self.cards_frame.bind(
            "<Configure>",
            lambda _e: self.canvas.configure(scrollregion=self.canvas.bbox("all")),
        )
        self.canvas_window = self.canvas.create_window((0, 0), window=self.cards_frame, anchor="nw")
        self.canvas.bind(
            "<Configure>",
            lambda e: self.canvas.itemconfig(self.canvas_window, width=e.width),
        )
        self.canvas.configure(yscrollcommand=scrollbar.set)
        self.canvas.pack(side="left", fill="both", expand=True)
        scrollbar.pack(side="right", fill="y")

        # Mousewheel scrolling
        self.canvas.bind_all("<MouseWheel>", self._on_mousewheel)

        # Activity Log Panel
        log_frame = tk.Frame(self, bg=COLORS["surface"], padx=14, pady=8, highlightbackground=COLORS["border"], highlightthickness=1)
        log_frame.pack(fill="x", padx=22, pady=(0, 14))

        self.lbl_log_title = tk.Label(
            log_frame,
            text="",
            bg=COLORS["surface"],
            fg=COLORS["muted"],
            font=("Segoe UI Semibold", 9),
            anchor="w",
        )
        self.lbl_log_title.pack(fill="x")

        self.txt_log = tk.Text(
            log_frame,
            height=4,
            bg="#090B12",
            fg="#CBD5E1",
            insertbackground=COLORS["accent"],
            font=("Consolas", 9),
            relief="flat",
            state="disabled",
            wrap="word",
        )
        self.txt_log.pack(fill="x", pady=(4, 0))

    def _on_mousewheel(self, event):
        if event.widget != self.txt_log:
            self.canvas.yview_scroll(int(-1 * (event.delta / 120)), "units")

    def _t(self, key: str) -> str:
        return STRINGS[self.lang][key]

    def _log(self, message: str):
        self.txt_log.config(state="normal")
        self.txt_log.insert("end", f"> {message}\n")
        self.txt_log.see("end")
        self.txt_log.config(state="disabled")

    def _set_busy(self, busy: bool):
        self.busy = busy
        state = "disabled" if busy else "normal"
        for btn in (self.btn_scan, self.btn_fix_all, self.btn_backup, self.btn_copy):
            btn.config(state=state)

    def _apply_language(self):
        self.lbl_title.config(text=self._t("title"))
        self.lbl_subtitle.config(text=self._t("subtitle"))
        self.btn_scan.config(text=self._t("scan_btn"))
        self.btn_fix_all.config(text=self._t("fix_all_btn"))
        self.btn_backup.config(text=self._t("backup_btn"))
        self.btn_copy.config(text=self._t("copy_btn"))
        self.btn_lang.config(text=self._t("lang_btn"))
        self.lbl_log_title.config(text=self._t("log_title"))
        if self.doctor.results:
            self._render_results(self.doctor.results)
        else:
            self.lbl_status.config(text=self._t("ready"))

    def toggle_language(self):
        self.lang = "en" if self.lang == "ar" else "ar"
        self._apply_language()

    # ------------------------------------------------------------------
    # Scan & Fix Workflows
    # ------------------------------------------------------------------
    def start_scan(self):
        if self.busy:
            return
        self._set_busy(True)
        self.lbl_status.config(text=self._t("scanning"), fg=COLORS["accent"])
        self._log("Running read-only system scan...")

        def worker():
            results = self.doctor.run_all_checks()
            self.after(0, lambda: self._on_scan_complete(results))

        threading.Thread(target=worker, daemon=True).start()

    def _on_scan_complete(self, results: List[CheckResult]):
        self._render_results(results)
        self._set_busy(False)
        ok_c = sum(1 for r in results if r.status == "ok")
        warn_c = sum(1 for r in results if r.status == "warn")
        err_c = sum(1 for r in results if r.status == "error")
        self._log(f"Scan finished: {ok_c} OK, {warn_c} WARN, {err_c} FAIL.")

    def _render_results(self, results: List[CheckResult]):
        for w in self.cards_frame.winfo_children():
            w.destroy()

        ok_c = sum(1 for r in results if r.status == "ok")
        warn_c = sum(1 for r in results if r.status == "warn")
        err_c = sum(1 for r in results if r.status == "error")

        status_color = COLORS["error"] if err_c > 0 else (COLORS["warn"] if warn_c > 0 else COLORS["ok"])
        self.lbl_status.config(
            text=self._t("summary_tpl").format(ok=ok_c, warn=warn_c, err=err_c),
            fg=status_color,
        )

        is_ar = self.lang == "ar"
        for res in results:
            self._create_result_card(res, is_ar)

    def _create_result_card(self, res: CheckResult, is_ar: bool):
        accent_map = {
            "ok": (COLORS["ok"], COLORS["ok_bg"], self._t("status_ok")),
            "warn": (COLORS["warn"], COLORS["warn_bg"], self._t("status_warn")),
            "error": (COLORS["error"], COLORS["error_bg"], self._t("status_err")),
        }
        fg_col, badge_bg, badge_text = accent_map.get(res.status, (COLORS["muted"], COLORS["surface_alt"], res.status))

        card = tk.Frame(
            self.cards_frame,
            bg=COLORS["surface"],
            highlightbackground=COLORS["border"],
            highlightthickness=1,
        )
        card.pack(fill="x", pady=5)

        # Left color accent strip
        tk.Frame(card, bg=fg_col, width=5).pack(side="left", fill="y")

        body = tk.Frame(card, bg=COLORS["surface"], padx=14, pady=10)
        body.pack(side="left", fill="both", expand=True)

        top_row = tk.Frame(body, bg=COLORS["surface"])
        top_row.pack(fill="x")

        badge = tk.Label(
            top_row,
            text=f" {badge_text} ",
            bg=badge_bg,
            fg=fg_col,
            font=("Segoe UI Bold", 9),
            padx=6,
            pady=2,
        )
        badge.pack(side="left", padx=(0, 10))

        title_text = res.title_ar if is_ar else res.title_en
        tk.Label(
            top_row,
            text=title_text,
            bg=COLORS["surface"],
            fg=COLORS["text"],
            font=("Segoe UI Semibold", 11),
        ).pack(side="left")

        if res.fixable:
            fix_txt = (res.fix_label_ar if is_ar else res.fix_label_en) or ("إصلاح" if is_ar else "Fix")
            btn = HoverButton(
                top_row,
                text=fix_txt,
                bg=COLORS["btn_fix"],
                hover_bg=COLORS["btn_fix_hover"],
                command=lambda cid=res.id: self.start_single_fix(cid),
            )
            btn.config(pady=4, padx=10, font=("Segoe UI Semibold", 9))
            btn.pack(side="right")

        summary_text = res.summary_ar if is_ar else res.summary_en
        tk.Label(
            body,
            text=summary_text,
            bg=COLORS["surface"],
            fg="#CBD5E1",
            font=("Segoe UI", 10),
            anchor="w",
            justify="left",
            wraplength=780,
        ).pack(fill="x", pady=(5, 2))

        if res.details:
            tk.Label(
                body,
                text=res.details,
                bg=COLORS["surface"],
                fg=COLORS["muted"],
                font=("Consolas", 9),
                anchor="w",
                justify="left",
            ).pack(fill="x", pady=(2, 0))

    def start_single_fix(self, check_id: str):
        if self.busy:
            return
        self._set_busy(True)
        self._log(f"Applying safe fix for '{check_id}'...")

        def worker():
            ok, msg = self.doctor.fix_issue(check_id)
            self.after(0, lambda: self._on_fix_done([(check_id, ok, msg)]))

        threading.Thread(target=worker, daemon=True).start()

    def start_fix_all(self):
        if self.busy:
            return
        fixable = [r for r in self.doctor.results if r.fixable and r.status in ("error", "warn")]
        if not fixable:
            messagebox.showinfo(self._t("confirm_fix_title"), self._t("no_fixable"))
            return

        if not messagebox.askyesno(
            self._t("confirm_fix_title"),
            self._t("confirm_fix_msg").format(count=len(fixable)),
        ):
            return

        self._set_busy(True)
        self._log(f"Running Auto-Fix on {len(fixable)} item(s)...")

        def worker():
            outcomes = []
            for r in fixable:
                ok, msg = self.doctor.fix_issue(r.id)
                outcomes.append((r.id, ok, msg))
            self.after(0, lambda: self._on_fix_done(outcomes))

        threading.Thread(target=worker, daemon=True).start()

    def _on_fix_done(self, outcomes):
        for cid, ok, msg in outcomes:
            tag = "OK" if ok else "ERROR"
            self._log(f"[{tag}] {cid}: {msg}")
        self.lbl_status.config(text=self._t("fix_done"), fg=COLORS["accent"])
        self._set_busy(False)
        self.start_scan()

    def run_backup(self):
        if self.busy:
            return
        self._set_busy(True)
        self._log("Backing up RL Career Hub saves & custom worlds...")

        def worker():
            ok, msg = self.doctor.backup_career_saves()
            self.after(0, lambda: self._on_backup_done(ok, msg))

        threading.Thread(target=worker, daemon=True).start()

    def _on_backup_done(self, ok: bool, msg: str):
        self._set_busy(False)
        self._log(msg)
        if ok:
            messagebox.showinfo(self._t("backup_title"), msg)
        else:
            messagebox.showwarning(self._t("backup_title"), msg)

    def copy_discord_report(self):
        report = self.doctor.format_discord_report()
        self.clipboard_clear()
        self.clipboard_append(report)
        self.update()
        self._log("Anonymized Discord diagnostic report copied to clipboard.")
        messagebox.showinfo(self._t("copied_title"), self._t("copied_msg"))


if __name__ == "__main__":
    app = DoctorApp()
    app.mainloop()
