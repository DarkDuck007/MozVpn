#!/usr/bin/env python3
"""Automated on-device tests for Moz_Avalonia.Android (stdlib only).

Drives the installed app over adb through Avalonia's accessibility tree (uiautomator), the shell's network stack
(which the VPN routes) and an adb-forwarded SOCKS port. Install a build first with tools/android/deploy.sh.

    tools/android/device_test.py                 # run against the installed build
    tools/android/device_test.py --clean         # wipe app data first (first-run experience)
    tools/android/device_test.py --label aot     # name the results folder

Results (summary.md, summary.json, logcat, screenshots) go to artifacts/Moz_Avalonia/device-tests/<label>-<time>/.
Exit code 0 only when every test passed.
"""
from __future__ import annotations

import argparse
import json
import re
import shlex
import subprocess
import sys
import time
from dataclasses import dataclass
from pathlib import Path

PKG = "com.duckyvpn.mozvpn"
REPO = Path(__file__).resolve().parents[2]
SOCKS_FORWARD_PORT = 16375
DOWNLOAD_URL = "https://speed.cloudflare.com/__down?bytes={}"
IP_URL = "https://api.ipify.org"
MODE_BUTTON = "Switch mode"  # the header logo


@dataclass
class Node:
    cls: str
    text: str
    desc: str
    package: str
    bounds: tuple[int, int, int, int]
    clickable: bool
    enabled: bool

    @property
    def center(self):
        return (self.bounds[0] + self.bounds[2]) // 2, (self.bounds[1] + self.bounds[3]) // 2

    @property
    def label(self):
        return self.desc or self.text


class Device:
    def __init__(self, serial: str | None, out: Path):
        self.base = ["adb"] + (["-s", serial] if serial else [])
        self.out = out

    def run(self, *args: str, timeout: float = 60, check: bool = False) -> str:
        r = subprocess.run(self.base + list(args), capture_output=True, text=True,
                           encoding="utf-8", errors="replace", timeout=timeout)
        if check and r.returncode != 0:
            raise RuntimeError(f"adb {' '.join(args)} failed: {r.stderr.strip()}")
        return r.stdout.replace("\r", "")

    def shell(self, cmd: str, timeout: float = 60) -> str:
        return self.run("shell", cmd, timeout=timeout)

    def dump(self) -> list[Node]:
        xml = ""
        for _ in range(4):
            # Never kill a dump from inside the device shell: a half-dead uiautomator keeps its accessibility
            # registration and every later dump then crashes with "UiAutomationService already registered".
            try:
                self.shell("rm -f /sdcard/moz_ui.xml; uiautomator dump /sdcard/moz_ui.xml >/dev/null 2>&1", timeout=30)
            except subprocess.TimeoutExpired:
                self.shell("pkill -f uiautomator; true")
                time.sleep(2)
                continue
            xml = self.run("exec-out", "cat", "/sdcard/moz_ui.xml")
            if "<hierarchy" in xml:
                break
            time.sleep(1)
        nodes = []
        for m in re.finditer(r"<node [^>]*>", xml):
            a = dict(re.findall(r' ([\w-]+)="([^"]*)"', m.group(0)))
            b = tuple(int(v) for v in re.findall(r"\d+", a.get("bounds", "[0,0][0,0]")))
            unescape = lambda s: s.replace("&amp;", "&").replace("&lt;", "<").replace("&gt;", ">").replace("&quot;", '"').replace("&#10;", "\n")
            nodes.append(Node(a.get("class", ""), unescape(a.get("text", "")), unescape(a.get("content-desc", "")),
                              a.get("package", ""), b, a.get("clickable") == "true", a.get("enabled") != "false"))
        return nodes

    def tap(self, node: Node):
        x, y = node.center
        self.shell(f"input tap {x} {y}")

    def screenshot(self, name: str) -> Path:
        path = self.out / f"{name}.png"
        path.write_bytes(subprocess.run(self.base + ["exec-out", "screencap", "-p"], capture_output=True, timeout=30).stdout)
        return path


def find(nodes, cls=None, text=None, desc=None, package=None, regex=False):
    def match(value, want):
        if want is None:
            return True
        return re.search(want, value) is not None if regex else value == want
    return [n for n in nodes if match(n.cls, cls) and match(n.text, text) and match(n.desc, desc)
            and (package is None or n.package == package)]


def parse_rate(text: str) -> float:
    m = re.match(r"([\d.]+)\s*([KMG]?)B/s", text.strip())
    if not m:
        return float("nan")
    return float(m.group(1)) * {"": 1, "K": 1024, "M": 1024 ** 2, "G": 1024 ** 3}[m.group(2)]


class Suite:
    def __init__(self, dev: Device, args):
        self.dev = dev
        self.args = args
        self.results: list[dict] = []
        self.facts: dict[str, object] = {}

    # ------------------------------------------------------------------ helpers
    def log(self, msg: str):
        print(f"  {time.strftime('%H:%M:%S')} {msg}", flush=True)

    def handle_dialogs(self, nodes: list[Node], allow_stun_prompt: bool) -> bool:
        """Accept system/permission/first-run dialogs. Returns True when something was tapped."""
        for n in nodes:
            if n.package == "com.android.vpndialogs" and n.text.upper() == "OK":
                self.log("accepting the Android VPN consent dialog")
                self.facts["vpn_consent_prompted"] = True
                self.dev.tap(n)
                return True
            if n.package in ("com.android.permissioncontroller", "com.google.android.permissioncontroller") \
                    and n.text.lower() in ("allow", "while using the app"):
                self.log(f"granting permission prompt ({n.text})")
                self.dev.tap(n)
                return True
        if find(nodes, text="TUN troubleshooting", package=PKG):
            ok = find(nodes, cls="Button", text="OK", package=PKG)
            if ok:
                self.log("dismissing the one-time TUN troubleshooting notice")
                self.dev.tap(ok[0])
                return True
        if find(nodes, text="STUN Test Recommended", package=PKG):
            self.facts.setdefault("stun_prompt_seen", 0)
            self.facts["stun_prompt_seen"] += 1
            if not allow_stun_prompt:
                self.facts["stun_prompt_in_simple_view"] = True
            later = find(nodes, cls="Button", text="Later", package=PKG)
            if later:
                self.log("STUN recommendation shown -> Later")
                self.dev.tap(later[0])
                return True
        return False

    def ui(self, allow_stun_prompt=False, settle=True) -> list[Node]:
        nodes = self.dev.dump()
        while settle and self.handle_dialogs(nodes, allow_stun_prompt):
            time.sleep(1.2)
            nodes = self.dev.dump()
        return nodes

    def wait(self, predicate, timeout: float, allow_stun_prompt=False, interval=1.0):
        deadline = time.time() + timeout
        nodes = []
        while time.time() < deadline:
            nodes = self.ui(allow_stun_prompt)
            value = predicate(nodes)
            if value:
                return value, nodes
            time.sleep(interval)
        return None, nodes

    def is_simple(self, nodes):
        return bool(find(nodes, cls="EasyModeView")) and not find(nodes, cls="TabControl")

    def is_advanced(self, nodes):
        return bool(find(nodes, cls="TabControl")) and not find(nodes, cls="EasyModeView")

    def connect_button(self, nodes):
        hits = [n for n in find(nodes, cls="Button", package=PKG) if n.desc in ("Connect", "Disconnect", "Cancel", "Try again")]
        return hits[0] if hits else None

    def status(self, nodes) -> tuple[str, str]:
        """Easy-mode title and detail (the two lines above the button)."""
        view = find(nodes, cls="EasyModeView")
        button = self.connect_button(nodes)
        if not view or not button:
            return "", ""
        texts = [n for n in find(nodes, cls="TextBlock") if n.bounds[3] <= button.bounds[1] and n.bounds[1] >= view[0].bounds[1] and n.text]
        texts.sort(key=lambda n: n.bounds[1])
        return (texts[0].text if texts else ""), (texts[1].text if len(texts) > 1 else "")

    def card_value(self, nodes, caption: str) -> str:
        cap = find(nodes, text=caption, cls="TextBlock")
        if not cap:
            return ""
        c = cap[0]
        below = [n for n in nodes if n.cls in ("TextBlock", "SelectableTextBlock") and n.text and n.bounds[1] >= c.bounds[3] - 2
                 and abs(n.bounds[0] - c.bounds[0]) < 30 and n.bounds[1] - c.bounds[3] < 40]
        below.sort(key=lambda n: n.bounds[1])
        return below[0].text if below else ""

    def public_ip(self) -> str:
        for _ in range(4):  # the default network can take a moment to settle after the VPN changes
            ip = self.dev.shell(f"curl -s -m 15 {IP_URL}", timeout=30).strip()
            if re.fullmatch(r"[\d.]+|[\da-fA-F:]+", ip or "-"):
                return ip
            time.sleep(2)
        return ""

    def tun_up(self) -> bool:
        # Android denies the shell netlink link queries; address listing still works.
        return "tun" in self.dev.shell("ip -o addr 2>/dev/null | grep -o 'tun[0-9]*'")

    def notification(self) -> tuple[str, str] | None:
        out = self.dev.shell("dumpsys notification --noredact", timeout=30)
        for block in out.split("NotificationRecord(")[1:]:
            if f"pkg={PKG}" not in block.split("\n", 1)[0]:
                continue
            title = re.search(r"android\.title=\S+ \((.*)\)", block)
            text = re.search(r"android\.text=\S+ \((.*)\)", block)
            return (title.group(1) if title else "", text.group(1) if text else "")
        return None

    def connect(self, expect_name: str | None = None, timeout: float = 120) -> dict:
        nodes = self.ui()
        button = self.connect_button(nodes)
        assert button and button.desc in ("Connect", "Try again"), f"connect button not ready ({button.desc if button else 'missing'})"
        start = time.time()
        self.dev.tap(button)
        connected, nodes = self.wait(lambda ns: self.status(ns)[0].startswith("Connected to") and self.status(ns),
                                     timeout, interval=0.5)
        if not connected:
            title, detail = self.status(nodes)
            self.dev.screenshot(f"connect-failed-{int(start)}")
            raise AssertionError(f"not connected after {timeout:.0f} s: {title!r} / {detail!r}")
        title, detail = connected
        wall = time.time() - start
        name = title.removeprefix("Connected to ").strip()
        m = re.search(r"connected in ([\d.]+) s", detail)
        info = {"server": name, "detail": detail, "measured_s": float(m.group(1)) if m else None, "wall_s": round(wall, 1)}
        if expect_name:
            assert name == expect_name, f"connected to {name!r}, expected {expect_name!r}"
        # The tunnel is started right after the proxy connects; give TUN a moment.
        ok, _ = self.wait(lambda ns: self.tun_up(), 20)
        info["tun"] = bool(ok)
        return info

    def disconnect(self):
        nodes = self.ui()
        button = self.connect_button(nodes)
        assert button and button.desc == "Disconnect", f"button is {button.desc if button else 'missing'}"
        self.dev.tap(button)
        idle, nodes = self.wait(lambda ns: self.connect_button(ns) and self.connect_button(ns).desc == "Connect", 30)
        assert idle, f"still not idle: {self.status(nodes)}"
        down, _ = self.wait(lambda ns: not self.tun_up(), 20)
        assert down, "tun interface still up after disconnect"
        gone, _ = self.wait(lambda ns: self.notification() is None, 10)
        assert gone, f"VPN notification still showing after disconnect: {self.notification()}"

    def back_to_simple(self):
        nodes = self.ui(allow_stun_prompt=True)
        if self.is_advanced(nodes):
            self.dev.tap(find(nodes, cls="Button", text=MODE_BUTTON)[0])
            self.wait(self.is_simple, 10)

    def ensure_connected(self, test: str):
        """A dropped link is recorded once (see the 'connection stayed up' test) instead of failing every later test."""
        title, detail = self.status(self.ui())
        if title.startswith("Connected to"):
            return
        self.facts.setdefault("connection_losses", []).append(f"before '{test}': {title} / {detail}")
        self.dev.screenshot(f"connection-lost-{len(self.facts['connection_losses'])}")
        self.connect()

    def choose_server(self, title_text: str):
        nodes = self.ui()
        combo = find(nodes, cls="ComboBox")
        assert combo, "server ComboBox not found"
        self.dev.tap(combo[0])
        time.sleep(1.2)
        nodes = self.ui()
        items = [n for n in find(nodes, cls="TextBlock", text=title_text) if n.bounds[1] != combo[0].bounds[1]]
        if not items:  # the entry may sit below the fold of the drop-down
            items = find(nodes, cls="TextBlock", text=title_text)
        assert items, f"{title_text!r} not in the server list"
        self.dev.tap(items[-1])
        time.sleep(1.0)
        nodes = self.ui()
        assert find(nodes, cls="ComboBox", text=title_text) or find(nodes, cls="TextBlock", text=title_text), "selection did not stick"

    # ------------------------------------------------------------------ tests
    def test(self, name: str):
        def wrap(fn):
            print(f"\n[{name}]", flush=True)
            t0 = time.time()
            entry = {"name": name}
            try:
                detail = fn()
                entry.update(status="PASS", detail=detail or "")
                print(f"  PASS {detail or ''}", flush=True)
            except Exception as ex:  # noqa: BLE001 - every failure becomes a reported result
                entry.update(status="FAIL", detail=f"{type(ex).__name__}: {ex}")
                print(f"  FAIL {type(ex).__name__}: {ex}", flush=True)
                try:
                    self.dev.screenshot(f"fail-{re.sub(r'[^a-z0-9]+', '-', name.lower())}")
                    self.back_to_simple()  # keep one failure from cascading into the next tests
                except Exception:  # noqa: BLE001
                    pass
            entry["seconds"] = round(time.time() - t0, 1)
            self.results.append(entry)
            return fn
        return wrap

    def run(self):
        dev = self.dev
        stay_on = dev.shell("settings get global stay_on_while_plugged_in").strip()
        dev.shell("settings put global stay_on_while_plugged_in 7")
        dev.shell("input keyevent KEYCODE_WAKEUP; wm dismiss-keyguard")
        try:
            self._run()
        finally:
            dev.run("forward", "--remove", f"tcp:{SOCKS_FORWARD_PORT}")
            dev.shell(f"settings put global stay_on_while_plugged_in {stay_on or 0}")

    def _run(self):
        dev = self.dev
        pkg_info = dev.shell(f"dumpsys package {PKG}")
        self.facts["version"] = (re.search(r"versionName=(\S+)", pkg_info) or [None, "?"])[1]
        self.facts["device"] = dev.shell("getprop ro.product.model").strip() + " / Android " + dev.shell("getprop ro.build.version.release").strip()
        apk = dev.shell(f"pm path {PKG}").strip().removeprefix("package:")
        self.facts["nativeaot"] = "libMoz_Avalonia.Android.so" in dev.shell(f"unzip -l {apk} 2>/dev/null | grep -o 'lib[A-Za-z_.]*\\.so' | sort -u")

        if self.args.clean:
            dev.shell(f"pm clear {PKG}")
        dev.shell(f"am force-stop {PKG}")
        self.wait(lambda ns: not self.tun_up(), 15)
        self.facts["baseline_ip"] = self.public_ip()
        dev.run("logcat", "-c")

        @self.test("cold start")
        def _():
            launcher = dev.shell(f"cmd package resolve-activity --brief {PKG}").strip().splitlines()[-1]
            # The very first launch after install + pm clear can return before the activity reports
            # (output stops at "Stopping: ..."); measure again in that case.
            for _ in range(2):
                out = dev.shell(f"am start -S -W -n {launcher}", timeout=60)
                total = re.search(r"TotalTime: (\d+)", out)
                if total:
                    break
                time.sleep(3)
            assert total, out
            self.facts["cold_start_ms"] = int(total.group(1))
            ok, nodes = self.wait(lambda ns: self.connect_button(ns), 30)
            assert ok, "connect button never appeared"
            self.facts["pid"] = dev.shell(f"pidof {PKG}").strip()
            return f"TotalTime {total.group(1)} ms"

        @self.test("opens in the simple view without the STUN prompt")
        def _():
            # Let the startup dialogs (consent, notices, update check) play out.
            end = time.time() + 8
            while time.time() < end:
                nodes = self.ui()
                time.sleep(1)
            dev.screenshot("01-startup")
            assert self.is_simple(nodes), "simple view not showing at startup"
            assert not self.facts.get("stun_prompt_in_simple_view"), "STUN recommendation appeared in the simple view"
            button = self.connect_button(nodes)
            assert button and button.desc == "Connect", "connect button missing"
            return "simple view, no STUN prompt"

        @self.test("logo toggles Simple <-> Advanced (STUN prompt at most once)")
        def _():
            nodes = self.ui()
            logo = find(nodes, cls="Button", text=MODE_BUTTON)
            assert logo, "logo button not found"
            assert not find(nodes, cls="Button", text="Simple"), "separate Simple button still present"
            dev.tap(logo[0])
            ok, nodes = self.wait(self.is_advanced, 10, allow_stun_prompt=True)
            assert ok, "advanced view did not open"
            time.sleep(2)
            nodes = self.ui(allow_stun_prompt=True)
            dev.screenshot("02-advanced")
            seen_first = self.facts.get("stun_prompt_seen", 0)
            dev.tap(find(nodes, cls="Button", text=MODE_BUTTON)[0])
            ok, nodes = self.wait(self.is_simple, 10)
            assert ok, "logo did not return to the simple view"
            # Second visit: the STUN prompt must not come back this session.
            dev.tap(find(nodes, cls="Button", text=MODE_BUTTON)[0])
            self.wait(self.is_advanced, 10, allow_stun_prompt=True)
            time.sleep(2.5)
            nodes = self.ui(allow_stun_prompt=True)
            seen = self.facts.get("stun_prompt_seen", 0)
            assert seen <= 1, f"STUN prompt shown {seen} times"
            dev.tap(find(nodes, cls="Button", text=MODE_BUTTON)[0])
            ok, _ = self.wait(self.is_simple, 10)
            assert ok, "could not return to the simple view"
            return f"STUN prompt shown {seen} time(s) ({'on first advanced visit' if seen_first else 'not needed'})"

        conn: dict = {}

        @self.test("automatic connect (server race) + TUN")
        def _():
            info = self.connect()
            conn.update(info)
            dev.screenshot("03-connected")
            assert info["tun"], "TUN interface did not come up"
            expected = ("MozVPN", f"Connected to {info['server']}")
            note = None
            for _ in range(10):
                note = self.notification()
                if note == expected:
                    break
                time.sleep(1)
            self.facts["notification"] = note
            assert note == expected, f"notification {note}"
            return f"{info['server']} in {info['measured_s']} s (wall {info['wall_s']} s), tun up, notification ok"

        @self.test("device traffic leaves through the tunnel")
        def _():
            ip = self.public_ip()
            self.facts["vpn_ip"] = ip
            assert ip and ip != self.facts["baseline_ip"], f"public IP unchanged ({ip})"
            return f"{self.facts['baseline_ip']} -> {ip}"

        @self.test("SOCKS5 endpoint works (adb forward)")
        def _():
            nodes = self.ui()
            socks = self.card_value(nodes, "SOCKS5")
            m = re.search(r":(\d+)$", socks)
            assert m, f"SOCKS address not shown ({socks!r})"
            dev.run("forward", f"tcp:{SOCKS_FORWARD_PORT}", f"tcp:{m.group(1)}")
            r = subprocess.run(["curl", "-s", "-m", "20", "--socks5-hostname", f"127.0.0.1:{SOCKS_FORWARD_PORT}", IP_URL],
                               capture_output=True, text=True)
            assert r.stdout.strip() == self.facts.get("vpn_ip"), f"via SOCKS: {r.stdout.strip()!r}"
            return f"{socks} -> {r.stdout.strip()}"

        @self.test("20 MB download through TUN")
        def _():
            size = 20_000_000
            out = dev.shell(f"curl -s -m 180 -o /dev/null -w '%{{http_code}} %{{size_download}} %{{speed_download}}' '{DOWNLOAD_URL.format(size)}'", timeout=200)
            code, got, speed = out.split()
            assert code == "200" and int(float(got)) == size, f"http {code}, {got} bytes"
            self.facts["download_MBps"] = round(float(speed) / 1e6, 2)
            return f"{int(float(got)):,} bytes at {float(speed) / 1e6:.2f} MB/s"

        @self.test("6 parallel downloads + 6 aborted ones")
        def _():
            size = 5_000_000
            cmd = " ".join(f"(curl -s -m 180 -o /dev/null -w '%{{size_download}}\\n' '{DOWNLOAD_URL.format(size)}&n={i}' > /data/local/tmp/moz_dl{i}) &" for i in range(6))
            cmd += " " + " ".join(f"(curl -s -m 2 -o /dev/null '{DOWNLOAD_URL.format(50_000_000)}&a={i}') &" for i in range(6))
            out = dev.shell(cmd + " wait; cat /data/local/tmp/moz_dl*; rm -f /data/local/tmp/moz_dl*", timeout=240)
            sizes = [int(float(x)) for x in out.split()]
            assert sizes == [size] * 6, f"sizes {sizes}"
            return "6/6 complete"

        @self.test("traffic drains to idle after transfers")
        def _():
            def idle(ns):
                down, up = parse_rate(self.card_value(ns, "Down")), parse_rate(self.card_value(ns, "Up"))
                return (down, up) if down < 4096 and up < 4096 else None
            self.ensure_connected("traffic drains")
            got, nodes = self.wait(idle, 30, interval=2)
            down, up = self.card_value(nodes, "Down"), self.card_value(nodes, "Up")
            assert got, f"still busy after 30 s: down {down}, up {up}"
            # Stays idle (no runaway ACK/close chatter).
            time.sleep(10)
            nodes = self.ui()
            down, up = self.card_value(nodes, "Down"), self.card_value(nodes, "Up")
            assert parse_rate(down) < 4096 and parse_rate(up) < 4096, f"traffic came back: down {down}, up {up}"
            return f"down {down}, up {up} (keep-alives only)"

        @self.test("switching to Advanced while connected asks to disconnect")
        def _():
            self.ensure_connected("switching to Advanced")
            nodes = self.ui()
            dev.tap(find(nodes, cls="Button", text=MODE_BUTTON)[0])
            ok, nodes = self.wait(lambda ns: find(ns, text="Disconnect first?"), 10)
            assert ok, "no disconnect prompt"
            cancel = find(nodes, cls="Button", text="Cancel", package=PKG)
            assert cancel and find(nodes, cls="Button", text="Disconnect and switch"), "prompt buttons missing"
            dev.tap(cancel[0])
            time.sleep(1.5)
            nodes = self.ui()
            assert self.is_simple(nodes) and self.tun_up(), "Cancel did not keep the connection in the simple view"
            assert self.status(nodes)[0].startswith("Connected to"), "Cancel dropped the connection"
            return "Cancel keeps the connection"

        @self.test("disconnect restores direct traffic")
        def _():
            self.ensure_connected("disconnect")
            self.disconnect()
            ip = self.public_ip()
            assert ip and ip != self.facts.get("vpn_ip"), f"IP still the VPN's ({ip})"
            return f"idle, tun down, IP {ip}"

        @self.test("reconnect uses the learned fastest server")
        def _():
            info = self.connect()
            assert info["tun"], "TUN did not come up"
            again = f"{info['server']} in {info['measured_s']} s (wall {info['wall_s']} s)"
            self.disconnect()
            if conn.get("server"):
                assert info["server"] == conn["server"] or info["wall_s"] <= conn["wall_s"] + 3, \
                    f"first {conn['server']} {conn['wall_s']} s, now {again}"
            return again

        @self.test("pinned server from the list")
        def _():
            pick = self.args.pinned
            title = f"{pick} · UDP"
            self.choose_server(title)
            info = self.connect(expect_name=pick)
            ip = self.public_ip()
            self.disconnect()
            self.choose_server("Automatic (fastest)")
            return f"{pick} in {info['measured_s']} s, exit IP {ip}"

        @self.test("'Disconnect and switch' disconnects and opens Advanced")
        def _():
            info = self.connect()
            nodes = self.ui()
            dev.tap(find(nodes, cls="Button", text=MODE_BUTTON)[0])
            ok, nodes = self.wait(lambda ns: find(ns, cls="Button", text="Disconnect and switch"), 10)
            assert ok, "no disconnect prompt"
            dev.tap(ok[0])
            ok, nodes = self.wait(self.is_advanced, 20, allow_stun_prompt=True)
            assert ok, "advanced view did not open"
            down, _ = self.wait(lambda ns: not self.tun_up(), 20, allow_stun_prompt=True)
            assert down, "tunnel still up after Disconnect and switch"
            dev.tap(find(self.ui(allow_stun_prompt=True), cls="Button", text=MODE_BUTTON)[0])
            ok, _ = self.wait(self.is_simple, 10)
            assert ok, "could not return to the simple view"
            return f"disconnected from {info['server']} and switched"

        @self.test("connection stayed up through the session")
        def _():
            losses = self.facts.get("connection_losses", [])
            assert not losses, "; ".join(losses)
            return "no unexpected disconnects"

        @self.test("relaunch opens in the simple view again")
        def _():
            nodes = self.ui()
            dev.tap(find(nodes, cls="Button", text=MODE_BUTTON)[0])
            self.wait(self.is_advanced, 10, allow_stun_prompt=True)
            launcher = dev.shell(f"cmd package resolve-activity --brief {PKG}").strip().splitlines()[-1]
            self.facts.pop("stun_prompt_in_simple_view", None)
            dev.shell(f"am start -S -W -n {launcher}", timeout=60)
            ok, nodes = self.wait(lambda ns: self.connect_button(ns), 30)
            time.sleep(4)
            nodes = self.ui()
            assert self.is_simple(nodes), "relaunch did not open the simple view"
            assert not self.facts.get("stun_prompt_in_simple_view"), "STUN prompt appeared in the simple view"
            return "simple view after restart"

        @self.test("no crashes or unhandled exceptions")
        def _():
            log = dev.run("logcat", "-d", "-v", "threadtime", timeout=60)
            (self.dev.out / "logcat.txt").write_text(log)
            pids = {p for p in (self.facts.get("pid"), dev.shell(f"pidof {PKG}").strip()) if p}
            mine = [l for l in log.splitlines() if any(f" {p} " in l for p in pids)]
            (self.dev.out / "logcat-app.txt").write_text("\n".join(mine))
            crash_pids = set(re.findall(rf"Process: {re.escape(PKG)}, PID: (\d+)", log))
            fatal = [l for l in log.splitlines() if "AndroidRuntime" in l and (PKG in l or any(f" {p} " in l for p in crash_pids))]
            unhandled = [l for l in mine if "Unhandled" in l or "SIGSEGV" in l or "SIGABRT" in l]
            exceptions = [l for l in mine if re.search(r"\b\w+Exception\b", l)]
            self.facts["app_log_lines"] = len(mine)
            self.facts["exception_lines"] = len(exceptions)
            startup = [l.split("MozVpnStartup")[-1].strip(": ") for l in mine if "MozVpnStartup" in l]
            self.facts["startup_marks"] = startup[:12]
            assert not fatal and not unhandled, "\n".join((fatal + unhandled)[:5])
            return f"{len(mine)} app log lines, {len(exceptions)} lines mention exceptions (see logcat-app.txt)"

        mem = dev.shell(f"dumpsys meminfo {PKG} | grep -E 'TOTAL PSS|TOTAL:'").split()
        if len(mem) > 2:
            self.facts["memory_pss_kb"] = mem[2] if mem[0] == "TOTAL" and mem[1] == "PSS:" else mem[1]
        dev.screenshot("99-end")


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--serial")
    ap.add_argument("--clean", action="store_true", help="clear app data first")
    ap.add_argument("--label", default="run")
    ap.add_argument("--pinned", default="JP-Oracle-R", help="server name for the pinned-server test")
    args = ap.parse_args()
    out = REPO / "artifacts/Moz_Avalonia/device-tests" / f"{args.label}-{time.strftime('%Y%m%d-%H%M%S')}"
    out.mkdir(parents=True, exist_ok=True)
    suite = Suite(Device(args.serial, out), args)
    suite.run()

    passed = sum(r["status"] == "PASS" for r in suite.results)
    summary = {"label": args.label, "passed": passed, "total": len(suite.results), "facts": suite.facts, "results": suite.results}
    (out / "summary.json").write_text(json.dumps(summary, indent=2))
    lines = [f"# Device tests: {args.label}", "", f"{passed}/{len(suite.results)} passed", "",
             "| Test | Result | Detail | s |", "| --- | --- | --- | ---: |"]
    lines += [f"| {r['name']} | {r['status']} | {str(r['detail']).replace('|', '/')} | {r['seconds']} |" for r in suite.results]
    lines += ["", "```", json.dumps(suite.facts, indent=2), "```"]
    (out / "summary.md").write_text("\n".join(lines) + "\n")
    print(f"\n{passed}/{len(suite.results)} passed. Results: {out}")
    sys.exit(0 if passed == len(suite.results) else 1)


if __name__ == "__main__":
    main()
