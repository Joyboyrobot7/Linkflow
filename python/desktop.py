"""Tkinter front end for the independent Python implementation."""
from pathlib import Path
from queue import Empty, SimpleQueue
from threading import Event, Thread
from time import monotonic
import tkinter as tk
from tkinter import filedialog, messagebox, ttk
from urllib.parse import urlsplit

from linkflow import Cancelled, adapters, download


class Window:
    def __init__(self, root):
        self.root = root
        root.title("Linkflow  ·  Python")
        root.minsize(620, 440)
        root.protocol("WM_DELETE_WINDOW", self.close)
        icon = Path(__file__).resolve().parents[1] / "Linkflow" / "linkflow.ico"
        if icon.exists():
            root.iconbitmap(str(icon))
        self.messages = SimpleQueue()
        self.stop = Event()
        self.busy = self.closing = False
        self.choices = {}
        self.labels = {}
        style = ttk.Style(root)
        style.theme_use("clam")
        style.configure(".", font=("Segoe UI", 11), background="#f0f5f5", foreground="#173436")
        style.configure("Title.TLabel", font=("Segoe UI Semibold", 21))
        style.configure("TProgressbar", background="#007765", troughcolor="#d7e2e2")
        style.configure("Start.TButton", background="#007765", foreground="white", padding=9)
        style.map("Start.TButton", background=[("active", "#005d50"), ("disabled", "#789697")])
        page = ttk.Frame(root, padding=22)
        page.pack(fill="both", expand=True)
        page.columnconfigure(0, weight=1)
        ttk.Label(page, text="Linkflow", style="Title.TLabel").grid(row=0, sticky="w")
        self.refresh = ttk.Button(page, text="Refresh connections", command=self.scan)
        self.refresh.grid(row=0, column=1, sticky="e")
        ttk.Label(page, text="Direct download link").grid(row=1, sticky="w", pady=(15, 5))
        self.url = ttk.Entry(page)
        self.url.grid(row=2, columnspan=2, sticky="ew", ipady=5)
        self.url.focus()
        ttk.Label(page, text="Expected SHA-256 (optional)").grid(row=3, sticky="w", pady=(12, 5))
        self.checksum = ttk.Entry(page)
        self.checksum.grid(row=4, columnspan=2, sticky="ew", ipady=5)
        self.rows = ttk.Frame(page)
        self.rows.grid(row=5, columnspan=2, sticky="ew", pady=14)
        self.rows.columnconfigure(1, weight=1)
        self.status = tk.StringVar()
        ttk.Label(page, textvariable=self.status, wraplength=560).grid(
            row=6, columnspan=2, sticky="w", pady=6)
        self.bar = ttk.Progressbar(page)
        self.bar.grid(row=7, columnspan=2, sticky="ew", pady=(0, 14))
        self.start = ttk.Button(page, text="Save as and download", command=self.begin,
                                style="Start.TButton")
        self.start.grid(row=8, sticky="ew", padx=(0, 12))
        self.cancel = ttk.Button(page, text="Cancel", command=self.stop.set, state="disabled")
        self.cancel.grid(row=8, column=1, sticky="ew")
        self.scan()
        self.root.after(100, self.poll)

    def scan(self):
        self.status.set("Looking for connected IPv4 adapters…")
        self.refresh.configure(state="disabled")
        self.start.configure(state="disabled")

        def find():
            try:
                self.messages.put(("links", adapters()))
            except Exception as exc:
                self.messages.put(("error", str(exc)))
        Thread(target=find, daemon=True).start()

    def show_links(self, links):
        previous = {link: state.get() for link, state in self.choices.items()}
        for child in self.rows.winfo_children():
            child.destroy()
        self.choices.clear()
        self.labels.clear()
        for i, link in enumerate(links):
            flag = tk.BooleanVar(value=previous.get(link, True))
            self.choices[link] = flag
            ttk.Checkbutton(self.rows, variable=flag, text=link.name).grid(row=i, sticky="w", pady=3)
            label = ttk.Label(self.rows, text=link.ip)
            label.grid(row=i, column=1, sticky="e")
            self.labels[link] = label
        self.status.set("All selected links may use data, including metered ones."
                        if links else "Connect a network and click Refresh connections.")

    def begin(self):
        links = [link for link, flag in self.choices.items() if flag.get()]
        url = self.url.get().strip()
        checksum = self.checksum.get().strip()
        if not links or not url.lower().startswith(("http://", "https://")):
            self.status.set("Paste a direct file URL and select at least one connection.")
            return
        try:
            name = urlsplit(url).path.split("/")[-1]
        except ValueError:
            self.status.set("Invalid URL.")
            return
        path = filedialog.asksaveasfilename(title="Save to a new file", initialfile=name or "download.bin")
        if not path:
            return
        if Path(path).exists():
            self.status.set("File already exists. Choose another name.")
            return
        self.stop.clear()
        self.busy = True
        self.bar["value"] = 0
        self.status.set("Checking the server…")
        self.set_controls(False)
        for label in self.labels.values():
            label.configure(text="—")
        self.started = monotonic()

        def run():
            try:
                def update(*event):
                    self.messages.put(("progress", event))
                download(url, path, links, checksum, update, self.stop)
                self.messages.put(("done", Path(path).name))
            except Cancelled:
                self.messages.put(("error", "Download canceled."))
            except Exception as exc:
                self.messages.put(("error", str(exc)))
        Thread(target=run).start()

    def set_controls(self, enabled):
        for widget in [self.refresh, self.start, self.url, self.checksum, *self.rows.winfo_children()]:
            widget.configure(state="normal" if enabled else "disabled")
        self.cancel.configure(state="disabled" if enabled else "normal")

    def poll(self):
        try:
            while True:
                kind, value = self.messages.get_nowait()
                if kind == "progress":
                    mode, copied, total, counts = value
                    self.bar["value"] = 100 * copied / total if total else 0
                    speed = copied * 8e-6 / max(0.01, monotonic() - self.started)
                    self.status.set(f"{mode}   ·   {copied/1048576:.2f} MiB   ·   {speed:.1f} Mbps average")
                    for link, count in counts.items():
                        self.labels[link].configure(text=f"{count/1048576:.2f} MiB")
                    continue
                self.busy = False
                if self.closing:
                    self.root.destroy()
                    return
                if kind == "links":
                    self.show_links(value)
                elif kind == "done":
                    self.bar["value"] = 100
                    self.status.set("Saved " + value)
                else:
                    self.bar["value"] = 0
                    self.status.set(value)
                self.set_controls(True)
                if kind == "done":
                    self.url.delete(0, "end")
                    self.checksum.delete(0, "end")
        except Empty:
            self.root.after(100, self.poll)

    def close(self):
        if not self.busy:
            self.root.destroy()
        elif messagebox.askyesno("Linkflow", "Cancel this transfer and close Linkflow?"):
            self.closing = True
            self.stop.set()


if __name__ == "__main__":
    app = tk.Tk()
    Window(app)
    app.mainloop()
