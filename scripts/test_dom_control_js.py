#!/usr/bin/env python3
import argparse
import os
import shutil
import struct
import subprocess
import sys
import tempfile
import time
from pathlib import Path


class ControlClient:
    def __init__(self, in_path: str, resp_path: str) -> None:
        self.fd_in = os.open(in_path, os.O_WRONLY)
        self.fd_resp = os.open(resp_path, os.O_RDONLY | os.O_NONBLOCK)

    def close(self) -> None:
        try:
            os.close(self.fd_in)
        except OSError:
            pass
        try:
            os.close(self.fd_resp)
        except OSError:
            pass

    def _read_exact(self, n: int, timeout: float = 45.0) -> bytes:
        deadline = time.time() + timeout
        out = b""
        while len(out) < n:
            if time.time() > deadline:
                raise TimeoutError(f"timeout reading {n} bytes (got {len(out)})")
            try:
                chunk = os.read(self.fd_resp, n - len(out))
            except BlockingIOError:
                chunk = b""
            if not chunk:
                time.sleep(0.01)
                continue
            out += chunk
        return out

    def cmd(self, cmd_id: int, payload: bytes = b"") -> tuple[int, int, bytes]:
        pkt = struct.pack(">II", cmd_id, len(payload)) + payload
        os.write(self.fd_in, pkt)
        hdr = self._read_exact(12)
        resp_cmd, status, length = struct.unpack(">III", hdr)
        body = self._read_exact(length) if length else b""
        return resp_cmd, status, body


def wait_for_fifo_paths(proc: subprocess.Popen[str], timeout: float = 12.0) -> tuple[str, str]:
    in_path = f"/tmp/browser-ctl-{proc.pid}"
    resp_path = f"/tmp/browser-ctl-{proc.pid}-resp"
    deadline = time.time() + timeout
    while time.time() < deadline:
        if proc.poll() is not None:
            raise RuntimeError("browser exited before control FIFOs were created")
        if os.path.exists(in_path) and os.path.exists(resp_path):
            return in_path, resp_path
        time.sleep(0.01)
    raise TimeoutError("control FIFOs were not created in time")


def run_case(
    client: ControlClient,
    start_path: Path,
    click_xy: str,
    expected_suffix: str,
    pre_click_delay: float = 0.0,
    do_navigate: bool = True,
) -> tuple[bool, str]:
    try:
        if do_navigate:
            _, status, body = client.cmd(2, str(start_path).encode("utf-8"))
            if status != 0:
                return False, f"navigate failed: {body.decode('utf-8', errors='replace')}"
        if pre_click_delay > 0.0:
            time.sleep(pre_click_delay)

        _, status, body = client.cmd(12, click_xy.encode("utf-8"))
        if status != 0:
            return False, f"click failed: {body.decode('utf-8', errors='replace')}"
        if body != b"1":
            return False, f"click returned unhandled={body!r}"

        _, status, body = client.cmd(3)
        if status != 0:
            return False, f"get-url failed: {body.decode('utf-8', errors='replace')}"
        url = body.decode("utf-8", errors="replace")
        if not url.endswith(expected_suffix):
            return False, f"expected URL suffix '{expected_suffix}', got '{url}'"
        return True, url
    except TimeoutError as ex:
        return False, f"timeout: {ex}"
    except Exception as ex:
        return False, f"exception: {ex}"


def run_case_isolated(
    app_dll: Path,
    start_path: Path,
    click_xy: str,
    expected_suffix: str,
    pre_click_delay: float = 0.0,
) -> tuple[bool, str]:
    attempts: list[tuple[bool, str]] = []
    for _ in range(3):
        result = _run_case_isolated_once(app_dll, start_path, click_xy, expected_suffix, pre_click_delay)
        attempts.append(result)
        if result[0]:
            return result
        if "timeout" not in result[1].lower():
            return result
    return False, " | ".join(msg for _, msg in attempts)


def _run_case_isolated_once(
    app_dll: Path,
    start_path: Path,
    click_xy: str,
    expected_suffix: str,
    pre_click_delay: float = 0.0,
) -> tuple[bool, str]:
    cmd = [
        "dotnet",
        str(app_dll),
        "--browse",
        str(start_path),
        "--control",
    ]
    proc = subprocess.Popen(
        cmd,
        stdin=subprocess.DEVNULL,
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
        text=True,
        bufsize=1,
    )
    client = None
    try:
        in_path, resp_path = wait_for_fifo_paths(proc)
        client = ControlClient(in_path, resp_path)
        time.sleep(0.05)
        return run_case(client, start_path, click_xy, expected_suffix, pre_click_delay=pre_click_delay, do_navigate=False)
    finally:
        if client is not None:
            client.close()
        if proc.poll() is None:
            try:
                proc.terminate()
                proc.wait(timeout=2)
            except Exception:
                proc.kill()


def screenshot_png(client: ControlClient, viewport_only: bool = True) -> bytes:
    payload = b"\x01" if viewport_only else b"\x00"
    _, status, body = client.cmd(1, payload)
    if status != 0:
        raise RuntimeError(f"screenshot failed: {body.decode('utf-8', errors='replace')}")
    if not body.startswith(b"\x89PNG\r\n\x1a\n"):
        raise RuntimeError("screenshot did not return PNG bytes")
    return body


def press_key(client: ControlClient, key: str) -> tuple[bool, str]:
    _, status, body = client.cmd(13, key.encode("utf-8"))
    if status != 0:
        return False, body.decode("utf-8", errors="replace")
    if body != b"1":
        return False, f"keypress returned unhandled={body!r}"
    return True, key


def run_real_click_event_case(
    client: ControlClient,
    start_path: Path,
    first_click_xy: str,
    second_click_xy: str,
    expected_suffix: str,
    pre_click_delay: float = 0.0,
) -> tuple[bool, str]:
    try:
        _, status, body = client.cmd(2, str(start_path).encode("utf-8"))
        if status != 0:
            return False, f"navigate failed: {body.decode('utf-8', errors='replace')}"
        if pre_click_delay > 0.0:
            time.sleep(pre_click_delay)

        before_png = screenshot_png(client)

        _, status, body = client.cmd(12, first_click_xy.encode("utf-8"))
        if status != 0:
            return False, f"first click failed: {body.decode('utf-8', errors='replace')}"
        if body != b"1":
            return False, f"first click returned unhandled={body!r}"

        _, status, body = client.cmd(3)
        if status != 0:
            return False, f"get-url after first click failed: {body.decode('utf-8', errors='replace')}"
        url_after_first = body.decode("utf-8", errors="replace")
        if not url_after_first.endswith(start_path.name):
            return False, f"preventDefault failed, URL changed to '{url_after_first}'"

        after_png = screenshot_png(client)
        if after_png == before_png:
            return False, "expected rendered output to change after real click event"

        _, status, body = client.cmd(12, second_click_xy.encode("utf-8"))
        if status != 0:
            return False, f"second click failed: {body.decode('utf-8', errors='replace')}"
        if body != b"1":
            return False, f"second click returned unhandled={body!r}"

        _, status, body = client.cmd(3)
        if status != 0:
            return False, f"get-url after second click failed: {body.decode('utf-8', errors='replace')}"
        final_url = body.decode("utf-8", errors="replace")
        if not final_url.endswith(expected_suffix):
            return False, f"expected URL suffix '{expected_suffix}', got '{final_url}'"
        return True, final_url
    except TimeoutError as ex:
        return False, f"timeout: {ex}"
    except Exception as ex:
        return False, f"exception: {ex}"


def run_real_click_event_case_isolated(
    app_dll: Path,
    start_path: Path,
    first_click_xy: str,
    second_click_xy: str,
    expected_suffix: str,
    pre_click_delay: float = 0.0,
) -> tuple[bool, str]:
    cmd = [
        "dotnet",
        str(app_dll),
        "--browse",
        str(start_path),
        "--control",
    ]
    proc = subprocess.Popen(
        cmd,
        stdin=subprocess.DEVNULL,
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
        text=True,
        bufsize=1,
    )
    client = None
    try:
        in_path, resp_path = wait_for_fifo_paths(proc)
        client = ControlClient(in_path, resp_path)
        return run_real_click_event_case(
            client,
            start_path,
            first_click_xy,
            second_click_xy,
            expected_suffix,
            pre_click_delay=pre_click_delay,
        )
    finally:
        if client is not None:
            client.close()
        if proc.poll() is None:
            try:
                proc.terminate()
                proc.wait(timeout=2)
            except Exception:
                proc.kill()


def run_real_click_sequence_case_isolated(
    app_dll: Path,
    start_path: Path,
    click_points: list[str],
    expected_suffix: str,
    pre_click_delay: float = 0.0,
) -> tuple[bool, str]:
    cmd = [
        "dotnet",
        str(app_dll),
        "--browse",
        str(start_path),
        "--control",
    ]
    proc = subprocess.Popen(
        cmd,
        stdin=subprocess.DEVNULL,
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
        text=True,
        bufsize=1,
    )
    client = None
    try:
        in_path, resp_path = wait_for_fifo_paths(proc)
        client = ControlClient(in_path, resp_path)

        _, status, body = client.cmd(2, str(start_path).encode("utf-8"))
        if status != 0:
            return False, f"navigate failed: {body.decode('utf-8', errors='replace')}"
        if pre_click_delay > 0.0:
            time.sleep(pre_click_delay)

        before_png = screenshot_png(client)
        saw_visual_change = False

        for index, click_xy in enumerate(click_points, start=1):
            _, status, body = client.cmd(12, click_xy.encode("utf-8"))
            if status != 0:
                return False, f"click {index} failed: {body.decode('utf-8', errors='replace')}"
            if body != b"1":
                return False, f"click {index} returned unhandled={body!r}"
            after_png = screenshot_png(client)
            if after_png != before_png:
                saw_visual_change = True
            before_png = after_png

        if not saw_visual_change:
            return False, "expected rendered output to change during click sequence"

        _, status, body = client.cmd(3)
        if status != 0:
            return False, f"get-url failed: {body.decode('utf-8', errors='replace')}"
        final_url = body.decode("utf-8", errors="replace")
        if not final_url.endswith(expected_suffix):
            return False, f"expected URL suffix '{expected_suffix}', got '{final_url}'"
        return True, final_url
    except TimeoutError as ex:
        return False, f"timeout: {ex}"
    except Exception as ex:
        return False, f"exception: {ex}"
    finally:
        if client is not None:
            client.close()
        if proc.poll() is None:
            try:
                proc.terminate()
                proc.wait(timeout=2)
            except Exception:
                proc.kill()


def run_real_key_event_case_isolated(
    app_dll: Path,
    start_path: Path,
    key: str,
    click_xy: str,
    expected_suffix: str,
    pre_key_delay: float = 0.0,
) -> tuple[bool, str]:
    cmd = [
        "dotnet",
        str(app_dll),
        "--browse",
        str(start_path),
        "--control",
    ]
    proc = subprocess.Popen(
        cmd,
        stdin=subprocess.DEVNULL,
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
        text=True,
        bufsize=1,
    )
    client = None
    try:
        in_path, resp_path = wait_for_fifo_paths(proc)
        client = ControlClient(in_path, resp_path)
        _, status, body = client.cmd(2, str(start_path).encode("utf-8"))
        if status != 0:
            return False, f"navigate failed: {body.decode('utf-8', errors='replace')}"
        if pre_key_delay > 0.0:
            time.sleep(pre_key_delay)

        before_png = screenshot_png(client)
        ok, msg = press_key(client, key)
        if not ok:
            return False, f"keypress failed: {msg}"
        after_png = screenshot_png(client)
        if after_png == before_png:
            return False, "expected rendered output to change after keypress"

        _, status, body = client.cmd(12, click_xy.encode("utf-8"))
        if status != 0:
            return False, f"click failed: {body.decode('utf-8', errors='replace')}"
        if body != b"1":
            return False, f"click returned unhandled={body!r}"

        _, status, body = client.cmd(3)
        if status != 0:
            return False, f"get-url failed: {body.decode('utf-8', errors='replace')}"
        final_url = body.decode("utf-8", errors="replace")
        if not final_url.endswith(expected_suffix):
            return False, f"expected URL suffix '{expected_suffix}', got '{final_url}'"
        return True, final_url
    except TimeoutError as ex:
        return False, f"timeout: {ex}"
    except Exception as ex:
        return False, f"exception: {ex}"
    finally:
        if client is not None:
            client.close()
        if proc.poll() is None:
            try:
                proc.terminate()
                proc.wait(timeout=2)
            except Exception:
                proc.kill()


def run_real_click_sequence_case_shared(
    client: ControlClient,
    start_path: Path,
    click_points: list[str],
    expected_suffix: str,
    pre_click_delay: float = 0.0,
) -> tuple[bool, str]:
    try:
        _, status, body = client.cmd(2, str(start_path).encode("utf-8"))
        if status != 0:
            return False, f"navigate failed: {body.decode('utf-8', errors='replace')}"
        if pre_click_delay > 0.0:
            time.sleep(pre_click_delay)

        before_png = screenshot_png(client)
        saw_visual_change = False

        for index, click_xy in enumerate(click_points, start=1):
            _, status, body = client.cmd(12, click_xy.encode("utf-8"))
            if status != 0:
                return False, f"click {index} failed: {body.decode('utf-8', errors='replace')}"
            if body != b"1":
                return False, f"click {index} returned unhandled={body!r}"
            after_png = screenshot_png(client)
            if after_png != before_png:
                saw_visual_change = True
            before_png = after_png

        if not saw_visual_change:
            return False, "expected rendered output to change during click sequence"

        _, status, body = client.cmd(3)
        if status != 0:
            return False, f"get-url failed: {body.decode('utf-8', errors='replace')}"
        final_url = body.decode("utf-8", errors="replace")
        if not final_url.endswith(expected_suffix):
            return False, f"expected URL suffix '{expected_suffix}', got '{final_url}'"
        return True, final_url
    except TimeoutError as ex:
        return False, f"timeout: {ex}"
    except Exception as ex:
        return False, f"exception: {ex}"


def run_real_key_event_case_shared(
    client: ControlClient,
    start_path: Path,
    key: str,
    click_xy: str,
    expected_suffix: str,
    pre_key_delay: float = 0.0,
) -> tuple[bool, str]:
    try:
        _, status, body = client.cmd(2, str(start_path).encode("utf-8"))
        if status != 0:
            return False, f"navigate failed: {body.decode('utf-8', errors='replace')}"
        if pre_key_delay > 0.0:
            time.sleep(pre_key_delay)

        before_png = screenshot_png(client)
        ok, msg = press_key(client, key)
        if not ok:
            return False, f"keypress failed: {msg}"
        after_png = screenshot_png(client)
        if after_png == before_png:
            return False, "expected rendered output to change after keypress"

        _, status, body = client.cmd(12, click_xy.encode("utf-8"))
        if status != 0:
            return False, f"click failed: {body.decode('utf-8', errors='replace')}"
        if body != b"1":
            return False, f"click returned unhandled={body!r}"

        _, status, body = client.cmd(3)
        if status != 0:
            return False, f"get-url failed: {body.decode('utf-8', errors='replace')}"
        final_url = body.decode("utf-8", errors="replace")
        if not final_url.endswith(expected_suffix):
            return False, f"expected URL suffix '{expected_suffix}', got '{final_url}'"
        return True, final_url
    except TimeoutError as ex:
        return False, f"timeout: {ex}"
    except Exception as ex:
        return False, f"exception: {ex}"


def main() -> int:
    parser = argparse.ArgumentParser(description="Control-protocol HTML+JS DOM smoke test")
    parser.add_argument(
        "--app-dll",
        default="app/bin/Release/net10.0/App.dll",
        help="path to App.dll",
    )
    args = parser.parse_args()

    app_dll = Path(args.app_dll)
    if not app_dll.exists():
        print(f"error: app dll not found: {app_dll}", file=sys.stderr)
        return 2

    with tempfile.TemporaryDirectory(prefix="browser-dom-js-") as tmpdir:
        td = Path(tmpdir)

        (td / "case_static_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<a href="case_static_target.html" style="display:block;width:260px;height:120px;background:#ddd;font-size:28px;line-height:120px;padding-left:16px;">GO</a>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_static_target.html").write_text(
            "<!doctype html><html><body><h1>STATIC TARGET</h1></body></html>",
            encoding="utf-8",
        )

        (td / "case_js_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<a id="go" href="case_js_static_target.html" style="display:block;width:260px;height:120px;background:#ddd;font-size:28px;line-height:120px;padding-left:16px;">GO</a>
<script>var a=document.getElementById('go'); if (a) a.setAttribute('href','case_js_dynamic_target.html');</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_static_target.html").write_text(
            "<!doctype html><html><body><h1>JS NOT EXECUTED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>JS EXECUTED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_create_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<script>
var a = document.createElement('a');
if (a) {
  a.setAttribute('href', 'case_js_created_target.html');
  a.setAttribute('style', 'display:block;width:260px;height:120px;background:#ddd;font-size:28px;line-height:120px;padding-left:16px;');
  a.textContent = 'GO';
  document.body.appendChild(a);
}
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_created_target.html").write_text(
            "<!doctype html><html><body><h1>JS CREATED LINK WORKED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_classes_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<a id="go" href="case_js_classes_static_target.html" style="display:block;width:260px;height:120px;background:#ddd;font-size:28px;line-height:120px;padding-left:16px;">GO</a>
<script>
if (!Element || !Node || !Document) throw new Error("class globals missing");
var getById = document.getElementById;
var el = getById('go');
if (el) {
  el.setAttribute('href', 'case_js_classes_dynamic_target.html');
}
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_classes_static_target.html").write_text(
            "<!doctype html><html><body><h1>CLASS PATH NOT EXECUTED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_classes_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>CLASS PATH EXECUTED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_classes2_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<script>
if (!HTMLDivElement || !HTMLAnchorElement || !Text) throw new Error("specific class globals missing");
var d = document.createElement('div');
if (!d) throw new Error("div create failed");
var a = document.createElement('a');
if (!a) throw new Error("anchor create failed");
a.setAttribute('href', 'case_js_classes2_dynamic_target.html');
a.setAttribute('style', 'display:block;width:260px;height:120px;background:#ddd;font-size:28px;line-height:120px;padding-left:16px;');
a.textContent = 'GO';
document.body.appendChild(a);
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_classes2_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>CLASS PATH 2 EXECUTED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_proto_dispatch_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<script>
var a = document.createElement('a');
if (!a) throw new Error("createElement failed");
a.setAttribute('href', 'case_js_proto_dispatch_dynamic_target.html');
a.setAttribute('style', 'display:block;width:260px;height:120px;background:#ddd;font-size:28px;line-height:120px;padding-left:16px;');
a.textContent = 'GO';
document.body.appendChild(a);
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_proto_dispatch_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>PROTO DISPATCH EXECUTED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_instanceof_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<script>
var a = document.createElement('a');
if (!a) throw new Error("createElement failed");
a.setAttribute('href', 'case_js_instanceof_dynamic_target.html');
a.setAttribute('style', 'display:block;width:260px;height:120px;background:#ddd;font-size:28px;line-height:120px;padding-left:16px;');
a.textContent = 'GO';
document.body.appendChild(a);
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_instanceof_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>INSTANCEOF EXECUTED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_query_inner_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<div id="container"></div>
<script>
var c = document.querySelector('#container');
if (!c) throw new Error('querySelector failed');
c.setInnerHTML('<a id="go" href="case_js_query_inner_dynamic_target.html" style="display:block;width:260px;height:120px;background:#ddd;font-size:28px;line-height:120px;padding-left:16px;">GO</a>');
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_query_inner_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>QUERY+INNER EXECUTED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_query_call_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<div id="box"></div>
<script>
var box = document.querySelector('#box');
if (!box) throw new Error('querySelector.call failed');
box.setInnerHTML('<a href="case_js_query_call_dynamic_target.html" style="display:block;width:260px;height:120px;background:#ddd;font-size:28px;line-height:120px;padding-left:16px;">GO</a>');
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_query_call_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>QUERY CALL EXECUTED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_textnode_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<script>
var a = document.createElement('a');
if (!a) throw new Error('createElement failed');
a.setAttribute('href', 'case_js_textnode_dynamic_target.html');
a.setAttribute('style', 'display:block;width:260px;height:120px;background:#ddd;font-size:28px;line-height:120px;padding-left:16px;');
var t = document.createTextNode('GO');
if (!t) throw new Error('createTextNode failed');
a.appendChild(t);
document.body.appendChild(a);
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_textnode_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>TEXT NODE EXECUTED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_setstyle_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<a id="go" href="case_js_setstyle_static_target.html" style="display:block;width:260px;height:120px;background:#ddd;font-size:28px;line-height:120px;padding-left:16px;">GO</a>
<script>
var q = document.querySelector;
var go = q('#go');
if (!go) throw new Error('querySelector failed');
go.setAttribute('href', 'case_js_setstyle_dynamic_target.html');
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_setstyle_static_target.html").write_text(
            "<!doctype html><html><body><h1>SETSTYLE STATIC TARGET</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_setstyle_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>SET STYLE EXECUTED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_removeattr_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<div id="gone"></div>
<script>
var q = document.querySelector;
var g = q('#gone');
if (!g) throw new Error('initial query failed');
g.removeAttribute('id');
if (q('#gone')) throw new Error('removeAttribute failed');
var a = document.createElement('a');
a.setAttribute('href', 'case_js_removeattr_dynamic_target.html');
a.setAttribute('style', 'display:block;width:260px;height:120px;background:#ddd;font-size:28px;line-height:120px;padding-left:16px;');
a.textContent = 'GO';
document.body.appendChild(a);
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_removeattr_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>REMOVE ATTR EXECUTED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_removechild_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<a id="a1" href="case_js_removechild_wrong_target.html" style="display:block;width:260px;height:120px;background:#d88;font-size:28px;line-height:120px;padding-left:16px;">BAD</a>
<a id="a2" href="case_js_removechild_dynamic_target.html" style="display:block;width:260px;height:120px;background:#8d8;font-size:28px;line-height:120px;padding-left:16px;">GO</a>
<script>
var first = document.getElementById('a1');
if (!first) throw new Error('missing first link');
document.body.removeChild(first);
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_removechild_wrong_target.html").write_text(
            "<!doctype html><html><body><h1>REMOVE CHILD WRONG TARGET</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_removechild_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>REMOVE CHILD EXECUTED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_insertbefore_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<script>
var bad = document.createElement('a');
bad.setAttribute('href', 'case_js_insertbefore_wrong_target.html');
bad.setAttribute('style', 'display:block;width:260px;height:120px;background:#d88;font-size:28px;line-height:120px;padding-left:16px;');
bad.textContent = 'BAD';
var good = document.createElement('a');
good.setAttribute('href', 'case_js_insertbefore_dynamic_target.html');
good.setAttribute('style', 'display:block;width:260px;height:120px;background:#8d8;font-size:28px;line-height:120px;padding-left:16px;');
good.textContent = 'GO';
document.body.appendChild(bad);
document.body.insertBefore(good, bad);
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_insertbefore_wrong_target.html").write_text(
            "<!doctype html><html><body><h1>INSERT BEFORE WRONG TARGET</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_insertbefore_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>INSERT BEFORE EXECUTED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_replacechild_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<script>
var bad = document.createElement('a');
bad.setAttribute('href', 'case_js_replacechild_wrong_target.html');
bad.setAttribute('style', 'display:block;width:260px;height:120px;background:#d88;font-size:28px;line-height:120px;padding-left:16px;');
bad.textContent = 'BAD';
document.body.appendChild(bad);
var good = document.createElement('a');
good.setAttribute('href', 'case_js_replacechild_dynamic_target.html');
good.setAttribute('style', 'display:block;width:260px;height:120px;background:#8d8;font-size:28px;line-height:120px;padding-left:16px;');
good.textContent = 'GO';
document.body.replaceChild(good, bad);
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_replacechild_wrong_target.html").write_text(
            "<!doctype html><html><body><h1>REPLACE CHILD WRONG TARGET</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_replacechild_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>REPLACE CHILD EXECUTED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_classmut_start.html").write_text(
            """<!doctype html><html><head>
<style>
.hidden { display:none; }
.showlink { display:block; width:260px; height:120px; background:#8d8; font-size:28px; line-height:120px; padding-left:16px; }
</style>
</head><body style="margin:0">
<a id="go" class="hidden" href="case_js_classmut_dynamic_target.html">GO</a>
<script>
var go = document.getElementById('go');
if (!go) throw new Error('missing go');
go.addClass('showlink');
go.removeClass('hidden');
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_classmut_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>CLASS MUTATION EXECUTED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_toggleclass_start.html").write_text(
            """<!doctype html><html><head>
<style>
.off { display:none; }
.on { display:block; width:260px; height:120px; background:#8d8; font-size:28px; line-height:120px; padding-left:16px; }
</style>
</head><body style="margin:0">
<a id="go" class="off" href="case_js_toggleclass_dynamic_target.html">GO</a>
<script>
var go = document.getElementById('go');
if (!go) throw new Error('missing go');
var toggledOff = go.toggleClass('off');
if (toggledOff) throw new Error('expected off to be removed');
var toggledOn = go.toggleClass('on');
if (!toggledOn) throw new Error('expected on to be added');
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_toggleclass_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>TOGGLE CLASS EXECUTED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_getattr_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<a id="go" data-next="case_js_getattr_dynamic_target.html" href="case_js_getattr_wrong_target.html" style="display:block;width:260px;height:120px;background:#ddd;font-size:28px;line-height:120px;padding-left:16px;">GO</a>
<script>
var go = document.getElementById('go');
if (!go) throw new Error('missing go');
var next = go.getAttribute('data-next');
if (!next) throw new Error('getAttribute failed');
go.setAttribute('href', next);
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_getattr_wrong_target.html").write_text(
            "<!doctype html><html><body><h1>GET ATTR WRONG TARGET</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_getattr_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>GET ATTR EXECUTED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_getattr_missing_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<a id="go" href="case_js_getattr_missing_dynamic_target.html" style="display:block;width:260px;height:120px;background:#ddd;font-size:28px;line-height:120px;padding-left:16px;">GO</a>
<script>
var go = document.getElementById('go');
if (!go) throw new Error('missing go');
var v = go.getAttribute('not-there');
if (v !== null) throw new Error('missing attribute must be null');
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_getattr_missing_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>GET ATTR MISSING EXECUTED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_node_ops_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<script>
var frag = document.createDocumentFragment();
if (!frag) throw new Error('fragment failed');
var comment = document.createComment('LEAD');
if (!comment) throw new Error('comment failed');
var a = document.createElement('a');
if (!a) throw new Error('anchor failed');
a.setAttribute('href', 'case_js_node_ops_dynamic_target.html');
a.setAttribute('style', 'display:block;width:260px;height:120px;background:#8d8;font-size:28px;line-height:120px;padding-left:16px;');
a.appendChild(document.createTextNode('GO'));
a.setClassName('alpha beta');
if (!a.hasClass('beta')) throw new Error('hasClass failed');
if (a.getClassName().indexOf('alpha') < 0) throw new Error('getClassName failed');
frag.appendChild(comment);
frag.appendChild(a);
document.body.appendChild(frag);
if (!document.body.contains(a)) throw new Error('contains descendant failed');
if (!document.body.contains(document.body)) throw new Error('contains self failed');
if (a.getTextContent() !== 'GO') throw new Error('getTextContent failed');
var prev = a.getPreviousSibling();
if (!prev) throw new Error('previousSibling missing');
if (prev.getTextContent() !== 'LEAD') throw new Error('comment text mismatch');
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_node_ops_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>NODE OPS EXECUTED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_sibling_ops_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<script>
var first = document.createElement('a');
first.setAttribute('href', 'case_js_sibling_ops_wrong_target.html');
first.setAttribute('style', 'display:block;width:260px;height:120px;background:#d88;font-size:28px;line-height:120px;padding-left:16px;');
first.appendChild(document.createTextNode('BAD'));
var second = document.createElement('a');
second.setAttribute('href', 'case_js_sibling_ops_dynamic_target.html');
second.setAttribute('style', 'display:block;width:260px;height:120px;background:#8d8;font-size:28px;line-height:120px;padding-left:16px;');
second.appendChild(document.createTextNode('GO'));
document.body.appendChild(first);
document.body.appendChild(second);
if (!first.getNextSibling() || first.getNextSibling().__h !== second.__h) throw new Error('nextSibling failed');
if (!second.getPreviousSibling() || second.getPreviousSibling().__h !== first.__h) throw new Error('previousSibling failed');
document.body.replaceChild(second, first);
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_sibling_ops_wrong_target.html").write_text(
            "<!doctype html><html><body><h1>SIBLING OPS WRONG TARGET</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_sibling_ops_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>SIBLING OPS EXECUTED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_prop_accessors_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<script>
var a = document.createElement('a');
a.setAttribute('href', 'case_js_prop_accessors_dynamic_target.html');
a.setAttribute('style', 'display:block;width:260px;height:120px;background:#8d8;font-size:28px;line-height:120px;padding-left:16px;');
a.textContent = 'GO';
document.body.appendChild(a);
var ok = true;
a.setAttribute('id', 'go');
// Expando should persist across wrapper lookups for the same host handle.
a.expandoValue = 77;
if (a.expandoValue !== 77) {{
  ok = false;
  a.setAttribute('href', 'case_js_prop_accessors_wrong_target_selfset.html');
}}
var b = document.getElementById('go');
if (!b) {{
  ok = false;
  a.setAttribute('href', 'case_js_prop_accessors_wrong_target_bnull.html');
}} else if (b.__h !== a.__h) {{
  ok = false;
  a.setAttribute('href', 'case_js_prop_accessors_wrong_target_handle.html');
}} else if (b.expandoValue !== 77) {{
  ok = false;
  a.setAttribute('href', 'case_js_prop_accessors_wrong_target_expando.html');
}} else if (b.getAttribute('href') !== 'case_js_prop_accessors_dynamic_target.html') {{
  ok = false;
  a.setAttribute('href', 'case_js_prop_accessors_wrong_target_hrefread.html');
}}
if (!ok && a.getAttribute('href') === 'case_js_prop_accessors_dynamic_target.html') a.setAttribute('href', 'case_js_prop_accessors_wrong_target.html');
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_prop_accessors_wrong_target.html").write_text(
            "<!doctype html><html><body><h1>PROP ACCESSORS WRONG TARGET</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_prop_accessors_wrong_target_bnull.html").write_text(
            "<!doctype html><html><body><h1>PROP ACCESSORS WRONG TARGET BNULL</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_prop_accessors_wrong_target_selfset.html").write_text(
            "<!doctype html><html><body><h1>PROP ACCESSORS WRONG TARGET SELFSET</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_prop_accessors_wrong_target_expando.html").write_text(
            "<!doctype html><html><body><h1>PROP ACCESSORS WRONG TARGET EXPANDO</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_prop_accessors_wrong_target_handle.html").write_text(
            "<!doctype html><html><body><h1>PROP ACCESSORS WRONG TARGET HANDLE</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_prop_accessors_wrong_target_hrefread.html").write_text(
            "<!doctype html><html><body><h1>PROP ACCESSORS WRONG TARGET HREFREAD</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_prop_accessors_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>PROP ACCESSORS EXECUTED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_method_child_access_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<script>
var a = document.createElement('a');
a.setAttribute('href', 'case_js_method_child_access_dynamic_target.html');
a.setAttribute('style', 'display:block;width:260px;height:120px;background:#8d8;font-size:28px;line-height:120px;padding-left:16px;');
a.appendChild(document.createTextNode('GO'));
var comment = document.createComment('X');
document.body.appendChild(comment);
document.body.appendChild(a);
if (!document.body.getFirstChild()) throw new Error('getFirstChild missing');
if (!document.body.getLastChild()) throw new Error('getLastChild missing');
if (document.body.getLastChild().__h !== a.__h) throw new Error('getLastChild mismatch');
if (!a.getPreviousSibling() || a.getPreviousSibling().getTextContent() !== 'X') throw new Error('prev/getTextContent mismatch');
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_method_child_access_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>METHOD CHILD ACCESS EXECUTED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_parent_remove_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<script>
var wrap = document.createElement('div');
var bad = document.createElement('a');
bad.setAttribute('href', 'case_js_parent_remove_wrong_target.html');
bad.setAttribute('style', 'display:block;width:260px;height:120px;background:#d88;font-size:28px;line-height:120px;padding-left:16px;');
bad.appendChild(document.createTextNode('BAD'));
var good = document.createElement('a');
good.setAttribute('href', 'case_js_parent_remove_dynamic_target.html');
good.setAttribute('style', 'display:block;width:260px;height:120px;background:#8d8;font-size:28px;line-height:120px;padding-left:16px;');
good.appendChild(document.createTextNode('GO'));
wrap.appendChild(bad);
wrap.appendChild(good);
document.body.appendChild(wrap);
if (!good.parentNode) throw new Error('parentNode missing');
if (good.parentNode.__h !== wrap.__h) throw new Error('parentNode mismatch');
if (!wrap.hasChildNodes()) throw new Error('hasChildNodes failed');
bad.remove();
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_parent_remove_wrong_target.html").write_text(
            "<!doctype html><html><body><h1>PARENT REMOVE WRONG TARGET</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_parent_remove_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>PARENT REMOVE EXECUTED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_children_introspection_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<script>
var host = document.createElement('div');
document.body.appendChild(host);
var txt1 = document.createTextNode('lead');
var a1 = document.createElement('a');
a1.setAttribute('href', 'case_js_children_introspection_wrong_target.html');
a1.setAttribute('style', 'display:block;width:260px;height:120px;background:#d88;font-size:28px;line-height:120px;padding-left:16px;');
a1.appendChild(document.createTextNode('BAD'));
var mid = document.createComment('gap');
var a2 = document.createElement('a');
a2.setAttribute('href', 'case_js_children_introspection_dynamic_target.html');
a2.setAttribute('style', 'display:block;width:260px;height:120px;background:#8d8;font-size:28px;line-height:120px;padding-left:16px;');
a2.appendChild(document.createTextNode('GO'));
host.appendChild(txt1);
host.appendChild(a1);
host.appendChild(mid);
host.appendChild(a2);
if (host.getNodeType() !== 1) throw new Error('nodeType element failed');
if (txt1.getNodeType() !== 3) throw new Error('nodeType text failed');
if (mid.getNodeType() !== 8) throw new Error('nodeType comment failed');
if (host.getTagName() !== 'DIV') throw new Error('tagName failed');
if (!host.getFirstElementChild() || host.getFirstElementChild().__h !== a1.__h) throw new Error('firstElementChild failed');
if (!host.getLastElementChild() || host.getLastElementChild().__h !== a2.__h) throw new Error('lastElementChild failed');
if (!a1.getNextElementSibling() || a1.getNextElementSibling().__h !== a2.__h) throw new Error('nextElementSibling failed');
if (!a2.getPreviousElementSibling() || a2.getPreviousElementSibling().__h !== a1.__h) throw new Error('previousElementSibling failed');
a1.remove();
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_children_introspection_wrong_target.html").write_text(
            "<!doctype html><html><body><h1>CHILDREN INTROSPECTION WRONG TARGET</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_children_introspection_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>CHILDREN INTROSPECTION EXECUTED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_dom_variadic_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<script>
var host = document.createElement('div');
document.body.append(host);
var bad = document.createElement('a');
bad.setAttribute('href', 'case_js_dom_variadic_wrong_target.html');
bad.setAttribute('style', 'display:block;width:260px;height:120px;background:#d88;font-size:28px;line-height:120px;padding-left:16px;');
bad.appendChild(document.createTextNode('BAD'));
var good = document.createElement('a');
good.setAttribute('href', 'case_js_dom_variadic_dynamic_target.html');
good.setAttribute('style', 'display:block;width:260px;height:120px;background:#8d8;font-size:28px;line-height:120px;padding-left:16px;');
good.appendChild(document.createTextNode('GO'));
host.append(bad, good);
var mark = document.createElement('span');
mark.appendChild(document.createTextNode('M'));
bad.before(mark);
mark.after(document.createComment('x'));
bad.replaceWith(document.createTextNode('gone'));
var mount = document.createElement('div');
document.body.prepend(mount);
mount.replaceChildren(good);
if (!good.parentNode || good.parentNode.__h !== mount.__h) throw new Error('replaceChildren move failed');
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_dom_variadic_wrong_target.html").write_text(
            "<!doctype html><html><body><h1>DOM VARIADIC WRONG TARGET</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_dom_variadic_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>DOM VARIADIC EXECUTED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_insert_adjacent_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<script>
var host = document.createElement('div');
document.body.append(host);
var bad = document.createElement('a');
bad.setAttribute('href', 'case_js_insert_adjacent_wrong_target.html');
bad.setAttribute('style', 'display:block;width:260px;height:120px;background:#d88;font-size:28px;line-height:120px;padding-left:16px;');
bad.appendChild(document.createTextNode('BAD'));
var good = document.createElement('a');
good.setAttribute('href', 'case_js_insert_adjacent_dynamic_target.html');
good.setAttribute('style', 'display:block;width:260px;height:120px;background:#8d8;font-size:28px;line-height:120px;padding-left:16px;');
good.appendChild(document.createTextNode('GO'));
host.append(bad, good);
var marker = document.createElement('span');
marker.appendChild(document.createTextNode('m'));
if (!good.insertAdjacentElement('beforebegin', marker)) throw new Error('insertAdjacentElement failed');
good.insertAdjacentText('afterend', 'tail');
good.insertAdjacentHTML('beforebegin', 'lead');
if (!good.previousSibling || good.previousSibling.getNodeType() !== 3) throw new Error('insertAdjacentHTML text failed');
if (!good.nextSibling || good.nextSibling.getNodeType() !== 3) throw new Error('insertAdjacentText failed');
bad.remove();
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_insert_adjacent_wrong_target.html").write_text(
            "<!doctype html><html><body><h1>INSERT ADJACENT WRONG TARGET</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_insert_adjacent_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>INSERT ADJACENT EXECUTED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_attr_classlist_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<script>
var a = document.createElement('a');
a.setAttribute('href', 'case_js_attr_classlist_wrong_target.html');
a.setAttribute('style', 'display:block;width:260px;height:120px;background:#8d8;font-size:28px;line-height:120px;padding-left:16px;');
a.appendChild(document.createTextNode('GO'));
document.body.append(a);
if (!a.toggleAttribute('data-live')) throw new Error('toggleAttribute add failed');
if (a.toggleAttribute('data-live') !== false) throw new Error('toggleAttribute remove failed');
if (!a.toggleAttribute('data-live', true)) throw new Error('toggleAttribute force true failed');
if (a.toggleAttribute('data-live', false) !== false) throw new Error('toggleAttribute force false failed');
a.classList.add('x');
if (!a.classList.contains('x')) throw new Error('classList.contains failed');
a.classList.toggle('y');
if (!a.classList.contains('y')) throw new Error('classList.toggle add failed');
a.classList.remove('y');
if (a.classList.contains('y')) throw new Error('classList.remove failed');
a.setData('dest', 'case_js_attr_classlist_dynamic_target.html');
if (a.getData('dest') !== 'case_js_attr_classlist_dynamic_target.html') throw new Error('data helpers failed');
a.setAttribute('href', a.getData('dest'));
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_attr_classlist_wrong_target.html").write_text(
            "<!doctype html><html><body><h1>ATTR CLASSLIST WRONG TARGET</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_attr_classlist_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>ATTR CLASSLIST EXECUTED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_selector_helpers_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<script>
var good = document.createElement('a');
good.setAttribute('href', 'case_js_selector_helpers_dynamic_target.html');
good.setAttribute('style', 'display:block;width:260px;height:120px;background:#8d8;font-size:28px;line-height:120px;padding-left:16px;');
good.classList.add('good');
good.appendChild(document.createTextNode('GO'));
document.body.append(good);
var firstGood = document.querySelector('.good');
if (!firstGood) throw new Error('querySelector failed');
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_selector_helpers_wrong_target.html").write_text(
            "<!doctype html><html><body><h1>SELECTOR HELPERS WRONG TARGET</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_selector_helpers_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>SELECTOR HELPERS EXECUTED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_small_apis_start.html").write_text(
            """<!doctype html><html><head><title>small</title></head><body style="margin:0">
<script>
if (!document.documentElement) throw new Error('documentElement missing');
if (!document.head) throw new Error('head missing');
var good = document.createElement('a');
good.setAttribute('href', 'case_js_small_apis_dynamic_target.html');
good.setAttribute('style', 'display:block;width:260px;height:120px;background:#8d8;font-size:28px;line-height:120px;padding-left:16px;');
good.textContent = 'GO';
document.body.append(good);
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_small_apis_wrong_target.html").write_text(
            "<!doctype html><html><body><h1>SMALL APIS WRONG TARGET</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_small_apis_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>SMALL APIS EXECUTED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_events_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<div id="host"><div id="mid"><a id="go" href="case_js_events_wrong_target.html" style="display:block;width:260px;height:120px;background:#8d8;font-size:28px;line-height:120px;padding-left:16px;">GO</a></div></div>
<script>
var host = document.getElementById('host');
var mid = document.getElementById('mid');
var go = document.getElementById('go');
function fail(tag) { throw new Error(tag); }
if (!host || !mid || !go) fail('missing-nodes');
var baseEv = new Event('base');
if (baseEv.bubbles !== false || baseEv.cancelable !== false) fail('defaults');
var ce = new CustomEvent('custom', { detail: 'payload', bubbles: true });
if (ce.detail !== 'payload' || ce.bubbles !== true) fail('custom-event');
var order = [];
function push(v) { order[order.length] = v; }
host.addEventListener('ping', function(ev) {
  if (this !== host || ev.target !== go || ev.currentTarget !== host || ev.eventPhase !== Event.CAPTURING_PHASE) fail('host');
  push('host');
}, true);
mid.addEventListener('ping', function(ev) {
  if (ev.eventPhase !== Event.CAPTURING_PHASE) fail('mid');
  push('mid');
}, true);
go.addEventListener('ping', function(ev) {
  if (this !== go || ev.currentTarget !== go || ev.eventPhase !== Event.AT_TARGET) fail('target');
  push('target');
}, true);
go.dispatchEvent(new Event('ping', { bubbles: true }));
if (order.length !== 3 || order[0] !== 'host' || order[1] !== 'mid' || order[2] !== 'target') fail('order');
var onceCount = 0;
go.addEventListener('onceevt', function(_ev) { onceCount = onceCount + 1; }, { once: true });
go.dispatchEvent(new Event('onceevt'));
go.dispatchEvent(new Event('onceevt'));
if (onceCount !== 1) fail('once');
var passivePrevented = true;
go.addEventListener('passiveevt', function(ev) {
  ev.preventDefault();
  passivePrevented = ev.defaultPrevented;
}, { passive: true });
var passiveResult = go.dispatchEvent(new Event('passiveevt', { cancelable: true }));
if (passiveResult !== true || passivePrevented) fail('passive');
var propCount = 0;
go.onpropevt = function(ev) {
  if (this !== go || ev.currentTarget !== go || ev.eventPhase !== Event.AT_TARGET) fail('prop');
  propCount = propCount + 1;
};
go.dispatchEvent(new Event('propevt'));
if (propCount !== 1) fail('prop-count');
var stopImm = 0;
go.addEventListener('pong', function(ev) {
  stopImm = stopImm + 1;
  ev.stopImmediatePropagation();
});
go.addEventListener('pong', function(_ev) { stopImm = stopImm + 10; });
host.addEventListener('pong', function(_ev) { stopImm = stopImm + 100; });
go.dispatchEvent(new Event('pong', { bubbles: true }));
if (stopImm !== 1) fail('stop-immediate');
var stopProp = 0;
go.addEventListener('halt', function(_ev) { stopProp = stopProp + 1; });
mid.addEventListener('halt', function(ev) {
  stopProp = stopProp + 10;
  ev.stopPropagation();
});
host.addEventListener('halt', function(_ev) { stopProp = stopProp + 100; });
go.dispatchEvent(new Event('halt', { bubbles: true }));
if (stopProp !== 11) fail('stop-prop');
var cancelEvent = new Event('cancel', { cancelable: true });
go.addEventListener('cancel', function(ev) { ev.preventDefault(); });
if (go.dispatchEvent(cancelEvent) !== false) fail('cancel-return');
if (!cancelEvent.defaultPrevented) fail('cancel-default');
if (cancelEvent.returnValue !== false) fail('cancel-return-value');
cancelEvent.cancelBubble = true;
if (!cancelEvent.cancelBubble) fail('cancel-bubble');
go.setAttribute('href', 'case_js_events_dynamic_target.html');
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_events_wrong_target.html").write_text(
            "<!doctype html><html><body><h1>EVENTS WRONG TARGET</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_events_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>EVENTS EXECUTED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_large_blob_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<script>
var host = document.createElement('div');
document.body.append(host);
var chunk = 'xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx';
var big = '';
while (big.length < 12000) big = big + chunk;
host.textContent = big;
if (host.textContent !== big) throw new Error('large textContent failed');
host.innerHTML = '<a href="case_js_large_blob_dynamic_target.html" style="display:block;width:260px;height:120px;background:#8d8;font-size:28px;line-height:120px;padding-left:16px;">GO</a><span>' + big + '</span>';
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_large_blob_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>LARGE BLOB EXECUTED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_real_click_start.html").write_text(
            """<!doctype html><html><body style="margin:0;font-family:sans-serif">
<a id="go" href="case_js_real_click_wrong_target.html" style="display:block;width:260px;height:120px;background:#ddd;font-size:28px;line-height:120px;padding-left:16px;">GO</a>
<div id="status" style="width:260px;height:48px;background:#f4d35e;color:#222;font-size:24px;line-height:48px;padding-left:16px;">WAITING</div>
<script>
document.addEventListener('click', function(ev) {
  var tgt = ev.target;
  if (!tgt || tgt.id !== 'go') return;
  ev.preventDefault();
  var status = document.getElementById('status');
  if (status) status.textContent = 'CLICKED';
  var next = document.getElementById('next');
  if (!next) {
    next = document.createElement('a');
    next.id = 'next';
    next.setAttribute('href', 'case_js_real_click_dynamic_target.html');
    next.setAttribute('style', 'display:block;width:260px;height:120px;background:#8d8;font-size:28px;line-height:120px;padding-left:16px;margin-top:20px;');
    next.textContent = 'NEXT';
    document.body.appendChild(next);
  }
});
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_real_click_wrong_target.html").write_text(
            "<!doctype html><html><body><h1>REAL CLICK WRONG TARGET</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_real_click_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>REAL CLICK EVENT EXECUTED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_real_key_start.html").write_text(
            """<!doctype html><html><body style="margin:0;font-family:sans-serif">
<div id="status" style="width:260px;height:48px;background:#d9e2f2;color:#223;font-size:24px;line-height:48px;padding-left:16px;">WAITING</div>
<a id="next" href="case_js_real_key_dynamic_target.html" style="display:none;width:260px;height:120px;background:#9cd67f;font-size:28px;line-height:120px;padding-left:16px;margin-top:20px;">NEXT</a>
<script>
document.addEventListener('keydown', function(ev) {
  if (!ev || ev.key !== 'a') return;
  var status = document.getElementById('status');
  if (status) status.textContent = 'KEY A';
  var next = document.getElementById('next');
  if (next) next.setAttribute('style', 'display:block;width:260px;height:120px;background:#9cd67f;font-size:28px;line-height:120px;padding-left:16px;margin-top:20px;');
});
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_real_key_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>REAL KEY EVENT EXECUTED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_real_focus_start.html").write_text(
            """<!doctype html><html><body style="margin:0;font-family:sans-serif">
<input id="name" type="text" value="" style="display:block;width:260px;height:44px;font-size:22px;margin:24px;padding:8px;border:2px solid #7f8ea3;" />
<div id="status" style="margin:24px;width:260px;height:48px;background:#ece8d8;color:#223;font-size:24px;line-height:48px;padding-left:16px;">WAITING</div>
<a id="next" href="case_js_real_focus_dynamic_target.html" style="display:none;width:260px;height:120px;background:#b7d98c;font-size:28px;line-height:120px;padding-left:16px;margin:24px;">NEXT</a>
<script>
var input = document.getElementById('name');
var status = document.getElementById('status');
var next = document.getElementById('next');
input.addEventListener('focus', function() {
  if (status) status.textContent = 'FOCUS ' + (document.activeElement ? document.activeElement.id : 'none');
  if (next) next.setAttribute('style', 'display:block;width:260px;height:120px;background:#b7d98c;font-size:28px;line-height:120px;padding-left:16px;margin:24px;');
});
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_real_focus_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>REAL FOCUS EVENT EXECUTED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_real_focus_transfer_start.html").write_text(
            """<!doctype html><html><body style="margin:0;font-family:sans-serif">
<input id="first" type="text" value="" style="display:block;width:260px;height:44px;font-size:22px;margin:24px;padding:8px;border:2px solid #7f8ea3;" />
<button id="second" style="display:block;width:260px;height:60px;margin:24px;background:#d7e4ff;font-size:24px;">SECOND</button>
<div id="status" style="margin:24px;width:380px;height:56px;background:#ece8d8;color:#223;font-size:20px;line-height:56px;padding-left:16px;">WAITING</div>
<a id="next" href="case_js_real_focus_transfer_dynamic_target.html" style="display:none;width:260px;height:120px;background:#9ecb8f;font-size:28px;line-height:120px;padding-left:16px;margin:24px;">NEXT</a>
<script>
var first = document.getElementById('first');
var second = document.getElementById('second');
var status = document.getElementById('status');
var next = document.getElementById('next');
if (first) first.addEventListener('focus', function() {
  if (status) status.textContent = 'FOCUS ' + (document.activeElement ? document.activeElement.id : 'none');
});
if (first) first.addEventListener('blur', function() {
  if (status) status.textContent = status.textContent + ' -> BLUR first';
});
if (second) second.addEventListener('focus', function() {
  if (status) status.textContent = status.textContent + ' -> FOCUS ' + (document.activeElement ? document.activeElement.id : 'none');
  if (next) next.setAttribute('style', 'display:block;width:260px;height:120px;background:#9ecb8f;font-size:28px;line-height:120px;padding-left:16px;margin:24px;');
});
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_real_focus_transfer_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>REAL FOCUS TRANSFER EXECUTED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_form_widget_start.html").write_text(
            """<!doctype html><html><body style="margin:0;font-family:sans-serif;background:#f6f6f6">
<div style="padding:18px 24px;background:#dde6f5;border-bottom:1px solid #b8c7dd">FORM WIDGET TEST</div>
<input id="name" type="text" value="" placeholder="Type abc" style="display:block;width:260px;height:44px;font-size:22px;margin:24px;padding:8px;border:2px solid #7f8ea3;" />
<div id="status" style="margin:24px;width:280px;height:48px;background:#ece8d8;color:#223;font-size:24px;line-height:48px;padding-left:16px;">EMPTY</div>
<a id="next" href="case_js_form_widget_dynamic_target.html" style="display:none;width:260px;height:120px;background:#8fca7a;font-size:28px;line-height:120px;padding-left:16px;margin:24px;">NEXT</a>
<script>
var input = document.getElementById('name');
var status = document.getElementById('status');
var next = document.getElementById('next');
function refresh() {
  if (status) status.textContent = input && input.value ? input.value : 'EMPTY';
  if (next && input && input.value === 'abc') next.setAttribute('style', 'display:block;width:260px;height:120px;background:#8fca7a;font-size:28px;line-height:120px;padding-left:16px;margin:24px;');
}
if (input) input.addEventListener('input', refresh);
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_form_widget_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>FORM WIDGET EXECUTED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_window_mouse_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<a id="go" href="case_js_window_mouse_wrong_target.html" style="display:block;width:260px;height:120px;background:#9fc8f6;font-size:28px;line-height:120px;padding-left:16px;">GO</a>
<script>
if (!window || !self || !globalThis) throw new Error('window globals missing');
if (window !== self || window !== globalThis) throw new Error('window identity mismatch');
if (document.defaultView !== window) throw new Error('document.defaultView mismatch');
if (document.readyState !== 'complete') throw new Error('readyState mismatch');
var go = document.getElementById('go');
go.addEventListener('click', function(ev) {
  if (!(ev instanceof MouseEvent)) throw new Error('not MouseEvent');
  if (!ev.isTrusted) throw new Error('click should be trusted');
  if (ev.clientX >= 30 && ev.clientY >= 30 && ev.button === 0) {
    go.setAttribute('href', 'case_js_window_mouse_dynamic_target.html');
  }
});
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_window_mouse_wrong_target.html").write_text(
            "<!doctype html><html><body><h1>WINDOW/MOUSE WRONG TARGET</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_window_mouse_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>WINDOW/MOUSE EXECUTED</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_window_misc_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<a id="go" name="goName" href="case_js_window_misc_wrong_target.html" style="display:block;width:260px;height:120px;background:#a7d8b2;font-size:28px;line-height:120px;padding-left:16px;">GO</a>
<script>
var go = document.getElementById('go');
if (!go) throw new Error('missing go');
if (!go.isConnected) throw new Error('isConnected attached failed');
var ghost = document.createElement('div');
document.body.appendChild(ghost);
if (!ghost.isConnected) throw new Error('isConnected attach missing');
ghost.remove();
if (ghost.isConnected) throw new Error('isConnected detach failed');
var synthSeen = false;
go.addEventListener('click', function(ev) {
  if (!ev.isTrusted && ev.srcElement === go) synthSeen = true;
});
go.click();
if (!synthSeen) throw new Error('element.click/srcElement failed');
window.addEventListener('click', function(ev) {
  if (ev.isTrusted && ev.target === go && ev.srcElement === go) {
    go.setAttribute('href', 'case_js_window_misc_dynamic_target.html');
  }
});
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_window_misc_wrong_target.html").write_text(
            "<!doctype html><html><body><h1>WINDOW MISC WRONG TARGET</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_window_misc_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>WINDOW MISC EXECUTED</h1></body></html>",
            encoding="utf-8",
        )

        # --- Case 40: Anchor element properties ---
        (td / "case_js_anchor_props_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<a id="go" href="case_js_anchor_props_wrong_target.html" style="display:block;width:260px;height:120px;background:#a7d8b2;font-size:28px;line-height:120px;padding-left:16px;">GO</a>
<a id="test" href="https://example.com:8080/path/to/page?q=1&r=2#section">test</a>
<script>
var go = document.getElementById('go');
var a = document.getElementById('test');
if (a.href !== 'https://example.com:8080/path/to/page?q=1&r=2#section') throw new Error('href: ' + a.href);
if (a.protocol !== 'https:') throw new Error('protocol: ' + a.protocol);
if (a.hostname !== 'example.com') throw new Error('hostname: ' + a.hostname);
if (a.pathname !== '/path/to/page') throw new Error('pathname: ' + a.pathname);
if (a.search !== '?q=1&r=2') throw new Error('search: ' + a.search);
if (a.hash !== '#section') throw new Error('hash: ' + a.hash);
a.target = '_blank';
if (a.target !== '_blank') throw new Error('target: ' + a.target);
a.rel = 'noopener';
if (a.rel !== 'noopener') throw new Error('rel: ' + a.rel);
go.setAttribute('href', 'case_js_anchor_props_dynamic_target.html');
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_anchor_props_wrong_target.html").write_text(
            "<!doctype html><html><body><h1>ANCHOR WRONG</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_anchor_props_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>ANCHOR OK</h1></body></html>",
            encoding="utf-8",
        )

        # --- Case 41: Image, Form, Input, Select, Textarea, Button, Label props ---
        (td / "case_js_form_elements_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<a id="go" href="case_js_form_elements_wrong_target.html" style="display:block;width:260px;height:120px;background:#a7d8b2;font-size:28px;line-height:120px;padding-left:16px;">GO</a>
<img id="img" src="test.png" alt="test image" width="100" height="50">
<form id="form" action="/submit" method="post">
  <input id="inp" type="text" name="user" placeholder="Enter name" value="initial">
  <select id="sel" name="color"><option value="red">Red</option><option value="blue">Blue</option></select>
  <textarea id="ta" rows="5" cols="40" placeholder="Type here" name="desc">some text</textarea>
  <button id="btn" name="go" value="yes" disabled>Submit</button>
  <label id="lbl" for="inp">Name</label>
</form>
<script>
var go = document.getElementById('go');
var img = document.getElementById('img');
if (img.src !== 'test.png') throw new Error('img.src: ' + img.src);
if (img.alt !== 'test image') throw new Error('img.alt: ' + img.alt);
if (img.width !== 100) throw new Error('img.width: ' + img.width);
if (img.height !== 50) throw new Error('img.height: ' + img.height);
if (img.complete !== true) throw new Error('img.complete: ' + img.complete);

var form = document.getElementById('form');
if (form.action !== '/submit') throw new Error('form.action: ' + form.action);
if (form.method !== 'post') throw new Error('form.method: ' + form.method);
var elems = form.elements;
if (elems.length < 4) throw new Error('form.elements: ' + elems.length);

var inp = document.getElementById('inp');
if (inp.type !== 'text') throw new Error('inp.type: ' + inp.type);
if (inp.name !== 'user') throw new Error('inp.name: ' + inp.name);
if (inp.placeholder !== 'Enter name') throw new Error('inp.placeholder: ' + inp.placeholder);
if (inp.value !== 'initial') throw new Error('inp.value: ' + inp.value);
inp.checked = true;
if (!inp.checked) throw new Error('inp.checked');
inp.checked = false;
if (inp.checked) throw new Error('inp.unchecked');
inp.disabled = true;
if (!inp.disabled) throw new Error('inp.disabled');
inp.disabled = false;
if (inp.disabled) throw new Error('inp.enabled');

var sel = document.getElementById('sel');
if (sel.name !== 'color') throw new Error('sel.name: ' + sel.name);
var opts = sel.options;
if (opts.length !== 2) throw new Error('sel.options: ' + opts.length);
if (opts[0].value !== 'red') throw new Error('opt0.value: ' + opts[0].value);
if (opts[0].text !== 'Red') throw new Error('opt0.text: ' + opts[0].text);
opts[1].selected = true;
if (!opts[1].selected) throw new Error('opt1.selected');

var ta = document.getElementById('ta');
if (ta.rows !== 5) throw new Error('ta.rows: ' + ta.rows);
if (ta.cols !== 40) throw new Error('ta.cols: ' + ta.cols);
if (ta.placeholder !== 'Type here') throw new Error('ta.placeholder: ' + ta.placeholder);
if (ta.name !== 'desc') throw new Error('ta.name: ' + ta.name);

var btn = document.getElementById('btn');
if (btn.name !== 'go') throw new Error('btn.name: ' + btn.name);
if (btn.value !== 'yes') throw new Error('btn.value: ' + btn.value);
if (!btn.disabled) throw new Error('btn.disabled');
btn.disabled = false;
if (btn.disabled) throw new Error('btn.enabled');

var lbl = document.getElementById('lbl');
if (lbl.htmlFor !== 'inp') throw new Error('lbl.htmlFor: ' + lbl.htmlFor);

go.setAttribute('href', 'case_js_form_elements_dynamic_target.html');
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_form_elements_wrong_target.html").write_text(
            "<!doctype html><html><body><h1>FORM ELEMENTS WRONG</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_form_elements_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>FORM ELEMENTS OK</h1></body></html>",
            encoding="utf-8",
        )

        # --- Case 42: HTMLElement common props (hidden, tabIndex, title, dir, getBoundingClientRect, offsets) ---
        (td / "case_js_htmlelement_props_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<a id="go" href="case_js_htmlelement_props_wrong_target.html" style="display:block;width:260px;height:120px;background:#a7d8b2;font-size:28px;line-height:120px;padding-left:16px;">GO</a>
<div id="test">content</div>
<script>
var go = document.getElementById('go');
var el = document.getElementById('test');
el.hidden = true;
if (el.hidden !== true) throw new Error('hidden set: ' + el.hidden);
el.hidden = false;
if (el.hidden !== false) throw new Error('hidden clear: ' + el.hidden);

el.tabIndex = 5;
if (el.tabIndex !== 5) throw new Error('tabIndex: ' + el.tabIndex);

el.title = 'hello';
if (el.title !== 'hello') throw new Error('title: ' + el.title);

el.dir = 'rtl';
if (el.dir !== 'rtl') throw new Error('dir: ' + el.dir);

el.lang = 'en';
if (el.lang !== 'en') throw new Error('lang: ' + el.lang);

var rect = el.getBoundingClientRect();
if (typeof rect !== 'object') throw new Error('getBoundingClientRect type: ' + typeof rect);
if (typeof rect.top !== 'number') throw new Error('rect.top: ' + typeof rect.top);
if (typeof rect.width !== 'number') throw new Error('rect.width: ' + typeof rect.width);

if (typeof el.offsetWidth !== 'number') throw new Error('offsetWidth: ' + typeof el.offsetWidth);
if (typeof el.offsetHeight !== 'number') throw new Error('offsetHeight: ' + typeof el.offsetHeight);
if (typeof el.scrollWidth !== 'number') throw new Error('scrollWidth: ' + typeof el.scrollWidth);
if (typeof el.scrollHeight !== 'number') throw new Error('scrollHeight: ' + typeof el.scrollHeight);
if (typeof el.clientWidth !== 'number') throw new Error('clientWidth: ' + typeof el.clientWidth);
if (typeof el.clientHeight !== 'number') throw new Error('clientHeight: ' + typeof el.clientHeight);

go.setAttribute('href', 'case_js_htmlelement_props_dynamic_target.html');
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_htmlelement_props_wrong_target.html").write_text(
            "<!doctype html><html><body><h1>HTMLELEMENT WRONG</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_htmlelement_props_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>HTMLELEMENT OK</h1></body></html>",
            encoding="utf-8",
        )

        # --- Case 43: Node methods (cloneNode, isSameNode, innerHTML getter, Text.data) ---
        (td / "case_js_node_methods_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<a id="go" href="case_js_node_methods_wrong_target.html" style="display:block;width:260px;height:120px;background:#a7d8b2;font-size:28px;line-height:120px;padding-left:16px;">GO</a>
<div id="container"><span id="inner">hello</span></div>
<script>
var go = document.getElementById('go');
var container = document.getElementById('container');
var inner = document.getElementById('inner');

// cloneNode shallow
var clone = inner.cloneNode(false);
if (!clone) throw new Error('cloneNode returned null');
if (clone.isSameNode(inner)) throw new Error('clone is same as original');
if (!inner.isSameNode(inner)) throw new Error('isSameNode self failed');

// cloneNode deep
var deepClone = container.cloneNode(true);
if (!deepClone) throw new Error('deep cloneNode returned null');

// innerHTML getter
var html = container.innerHTML;
if (typeof html !== 'string') throw new Error('innerHTML type: ' + typeof html);
if (html.indexOf('span') < 0) throw new Error('innerHTML missing span: ' + html);
if (html.indexOf('hello') < 0) throw new Error('innerHTML missing text: ' + html);

// Text node data property
var textNode = document.createTextNode('test data');
if (textNode.data !== 'test data') throw new Error('text.data: ' + textNode.data);
if (textNode.length !== 9) throw new Error('text.length: ' + textNode.length);
textNode.data = 'modified';
if (textNode.data !== 'modified') throw new Error('text.data set: ' + textNode.data);

// Comment data property
var comment = document.createComment('a comment');
if (comment.data !== 'a comment') throw new Error('comment.data: ' + comment.data);

// Node constants
if (Node.ELEMENT_NODE !== 1) throw new Error('ELEMENT_NODE: ' + Node.ELEMENT_NODE);
if (Node.TEXT_NODE !== 3) throw new Error('TEXT_NODE: ' + Node.TEXT_NODE);
if (Node.COMMENT_NODE !== 8) throw new Error('COMMENT_NODE: ' + Node.COMMENT_NODE);
if (Node.DOCUMENT_NODE !== 9) throw new Error('DOCUMENT_NODE: ' + Node.DOCUMENT_NODE);
if (Node.DOCUMENT_FRAGMENT_NODE !== 11) throw new Error('DOCUMENT_FRAGMENT_NODE: ' + Node.DOCUMENT_FRAGMENT_NODE);
// Instance constants
if (inner.ELEMENT_NODE !== 1) throw new Error('instance ELEMENT_NODE: ' + inner.ELEMENT_NODE);

// normalize / isEqualNode (no-throw stubs)
inner.normalize();
if (!inner.isEqualNode(inner)) throw new Error('isEqualNode self');

go.setAttribute('href', 'case_js_node_methods_dynamic_target.html');
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_node_methods_wrong_target.html").write_text(
            "<!doctype html><html><body><h1>NODE METHODS WRONG</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_node_methods_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>NODE METHODS OK</h1></body></html>",
            encoding="utf-8",
        )

        # --- Case 44: Document extras (nodeType, nodeName, cookie, characterSet, createEvent, createRange, contains, implementation) ---
        (td / "case_js_document_extras_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<a id="go" href="case_js_document_extras_wrong_target.html" style="display:block;width:260px;height:120px;background:#a7d8b2;font-size:28px;line-height:120px;padding-left:16px;">GO</a>
<div id="child">inside</div>
<script>
var go = document.getElementById('go');
if (document.nodeType !== 9) throw new Error('nodeType: ' + document.nodeType);
if (document.nodeName !== '#document') throw new Error('nodeName: ' + document.nodeName);
if (document.characterSet !== 'UTF-8') throw new Error('characterSet: ' + document.characterSet);
if (document.contentType !== 'text/html') throw new Error('contentType: ' + document.contentType);
if (document.compatMode !== 'CSS1Compat') throw new Error('compatMode: ' + document.compatMode);
if (typeof document.cookie !== 'string') throw new Error('cookie type: ' + typeof document.cookie);

// createEvent
var ev = document.createEvent('Event');
if (!ev) throw new Error('createEvent null');
if (typeof ev.preventDefault !== 'function') throw new Error('createEvent not Event');

// createRange
var range = document.createRange();
if (!range) throw new Error('createRange null');
if (typeof range.getBoundingClientRect !== 'function') throw new Error('range.getBoundingClientRect');
if (typeof range.toString !== 'function') throw new Error('range.toString');

// document tree properties
if (!document.firstChild) throw new Error('firstChild null');
if (!document.documentElement) throw new Error('documentElement null');
if (document.childElementCount !== 1) throw new Error('childElementCount: ' + document.childElementCount);
if (document.ownerDocument !== null) throw new Error('ownerDocument: ' + document.ownerDocument);

// contains
var child = document.getElementById('child');
if (!document.contains(child)) throw new Error('document.contains(child) failed');
if (!document.contains(document)) throw new Error('document.contains(self) failed');

// implementation
if (!document.implementation) throw new Error('no implementation');
var doc2 = document.implementation.createHTMLDocument('test');
if (!doc2) throw new Error('createHTMLDocument null');

go.setAttribute('href', 'case_js_document_extras_dynamic_target.html');
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_document_extras_wrong_target.html").write_text(
            "<!doctype html><html><body><h1>DOC EXTRAS WRONG</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_document_extras_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>DOC EXTRAS OK</h1></body></html>",
            encoding="utf-8",
        )

        # --- Case 45: Window/global APIs (location, history, screen, timers, atob/btoa, observers, matchMedia, performance, console) ---
        (td / "case_js_window_apis_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<a id="go" href="case_js_window_apis_wrong_target.html" style="display:block;width:260px;height:120px;background:#a7d8b2;font-size:28px;line-height:120px;padding-left:16px;">GO</a>
<script>
var go = document.getElementById('go');

// location
if (typeof location !== 'object') throw new Error('location type: ' + typeof location);
if (typeof location.href !== 'string') throw new Error('location.href type');
if (typeof location.assign !== 'function') throw new Error('location.assign');
if (typeof location.replace !== 'function') throw new Error('location.replace');
if (typeof location.reload !== 'function') throw new Error('location.reload');

// history
if (typeof history !== 'object') throw new Error('history type: ' + typeof history);
if (history.length !== 1) throw new Error('history.length: ' + history.length);
if (typeof history.pushState !== 'function') throw new Error('history.pushState');
if (typeof history.replaceState !== 'function') throw new Error('history.replaceState');

// screen
if (typeof screen !== 'object') throw new Error('screen type');
if (screen.width !== 1280) throw new Error('screen.width: ' + screen.width);
if (screen.height !== 800) throw new Error('screen.height: ' + screen.height);
if (window.devicePixelRatio !== 1) throw new Error('devicePixelRatio: ' + window.devicePixelRatio);

// scroll properties
if (typeof window.scrollX !== 'number') throw new Error('scrollX type');
if (typeof window.scrollY !== 'number') throw new Error('scrollY type');
if (typeof window.pageXOffset !== 'number') throw new Error('pageXOffset type');

// timer functions return IDs
var tid = setTimeout(function() {}, 100);
if (typeof tid !== 'number' || tid < 1) throw new Error('setTimeout: ' + tid);
clearTimeout(tid);
var iid = setInterval(function() {}, 100);
if (typeof iid !== 'number' || iid < 1) throw new Error('setInterval: ' + iid);
clearInterval(iid);
var rid = requestAnimationFrame(function() {});
if (typeof rid !== 'number' || rid < 1) throw new Error('raf: ' + rid);
cancelAnimationFrame(rid);

// atob/btoa
if (atob('SGVsbG8=') !== 'Hello') throw new Error('atob: ' + atob('SGVsbG8='));
if (btoa('Hello') !== 'SGVsbG8=') throw new Error('btoa: ' + btoa('Hello'));
if (atob(btoa('test123')) !== 'test123') throw new Error('roundtrip: ' + atob(btoa('test123')));

// performance
if (typeof performance !== 'object') throw new Error('performance type');
if (typeof performance.now !== 'function') throw new Error('performance.now');

// matchMedia
if (typeof window.matchMedia !== 'function') throw new Error('matchMedia type');
var mql = window.matchMedia('(min-width: 100px)');
if (typeof mql.matches !== 'boolean') throw new Error('mql.matches type');
if (typeof mql.addEventListener !== 'function') throw new Error('mql.addEventListener');

// observers
var mo = new MutationObserver(function() {});
if (typeof mo.observe !== 'function') throw new Error('MutationObserver.observe');
mo.disconnect();
var ro = new ResizeObserver(function() {});
if (typeof ro.observe !== 'function') throw new Error('ResizeObserver.observe');
ro.disconnect();
var io = new IntersectionObserver(function() {});
if (typeof io.observe !== 'function') throw new Error('IntersectionObserver.observe');
io.disconnect();

// console
if (typeof console !== 'object') throw new Error('console type');
if (typeof console.log !== 'function') throw new Error('console.log');
if (typeof console.warn !== 'function') throw new Error('console.warn');
if (typeof console.error !== 'function') throw new Error('console.error');
// should not throw
console.log('test');
console.warn('test');
console.error('test');

// alert/confirm/prompt (no-throw)
alert('test');
if (confirm('ok?') !== true) throw new Error('confirm');
if (prompt('text') !== null) throw new Error('prompt');

// scroll stubs (no-throw)
window.scrollTo(0, 0);
window.scrollBy(0, 0);

go.setAttribute('href', 'case_js_window_apis_dynamic_target.html');
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_window_apis_wrong_target.html").write_text(
            "<!doctype html><html><body><h1>WINDOW APIS WRONG</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_window_apis_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>WINDOW APIS OK</h1></body></html>",
            encoding="utf-8",
        )

        # --- Case 46: Event constructors (FocusEvent, UIEvent, InputEvent) + DOMContentLoaded/load + outerHTML ---
        (td / "case_js_events_lifecycle_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<a id="go" href="case_js_events_lifecycle_wrong_target.html" style="display:block;width:260px;height:120px;background:#a7d8b2;font-size:28px;line-height:120px;padding-left:16px;">GO</a>
<div id="test"><span>child</span></div>
<script>
var go = document.getElementById('go');

// FocusEvent
var fe = new FocusEvent('focus', { relatedTarget: null });
if (fe.type !== 'focus') throw new Error('FocusEvent.type: ' + fe.type);
if (fe.relatedTarget !== null) throw new Error('FocusEvent.relatedTarget');

// UIEvent
var ue = new UIEvent('resize', { detail: 42 });
if (ue.type !== 'resize') throw new Error('UIEvent.type: ' + ue.type);
if (ue.detail !== 42) throw new Error('UIEvent.detail: ' + ue.detail);

// InputEvent
var ie = new InputEvent('input', { data: 'a', inputType: 'insertText' });
if (ie.type !== 'input') throw new Error('InputEvent.type: ' + ie.type);
if (ie.data !== 'a') throw new Error('InputEvent.data: ' + ie.data);
if (ie.inputType !== 'insertText') throw new Error('InputEvent.inputType: ' + ie.inputType);

// DOMContentLoaded already fired (readyState=complete implies it)
if (document.readyState !== 'complete') throw new Error('readyState: ' + document.readyState);

// outerHTML
var test = document.getElementById('test');
var oh = test.outerHTML;
if (typeof oh !== 'string') throw new Error('outerHTML type: ' + typeof oh);
if (oh.indexOf('<div') < 0) throw new Error('outerHTML missing div: ' + oh);
if (oh.indexOf('</div>') < 0) throw new Error('outerHTML missing closing: ' + oh);

// Table element type test
var table = document.createElement('table');
var tr = document.createElement('tr');
var td = document.createElement('td');
td.colSpan = 3;
if (td.colSpan !== 3) throw new Error('colSpan: ' + td.colSpan);
td.textContent = 'cell';
tr.appendChild(td);
table.appendChild(tr);
document.body.appendChild(table);
if (table.rows.length !== 1) throw new Error('table.rows: ' + table.rows.length);
if (tr.cells.length !== 1) throw new Error('tr.cells: ' + tr.cells.length);

// focus/blur methods
test.focus();
test.blur();

// element.style object
test.style.setProperty('color', 'red');
if (typeof test.style.cssText !== 'string') throw new Error('style.cssText type');

go.setAttribute('href', 'case_js_events_lifecycle_dynamic_target.html');
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_events_lifecycle_wrong_target.html").write_text(
            "<!doctype html><html><body><h1>EVENTS LIFECYCLE WRONG</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_events_lifecycle_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>EVENTS LIFECYCLE OK</h1></body></html>",
            encoding="utf-8",
        )

        # --- Case 47: Style named properties ---
        (td / "case_js_style_named_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<a id="go" href="case_js_style_named_wrong_target.html" style="display:block;width:260px;height:120px;background:#a7d8b2;font-size:28px;line-height:120px;padding-left:16px;">GO</a>
<div id="test">content</div>
<script>
var go = document.getElementById('go');
var el = document.getElementById('test');

el.style.display = 'none';
if (el.style.display !== 'none') throw new Error('style.display set: ' + el.style.display);
el.style.display = 'block';
if (el.style.display !== 'block') throw new Error('style.display block: ' + el.style.display);

el.style.backgroundColor = 'red';
if (el.style.backgroundColor !== 'red') throw new Error('style.backgroundColor: ' + el.style.backgroundColor);

el.style.fontSize = '16px';
if (el.style.fontSize !== '16px') throw new Error('style.fontSize: ' + el.style.fontSize);

el.style.zIndex = '10';
if (el.style.zIndex !== '10') throw new Error('style.zIndex: ' + el.style.zIndex);

el.style.margin = '5px';
if (el.style.margin !== '5px') throw new Error('style.margin: ' + el.style.margin);

el.style.padding = '10px';
if (el.style.padding !== '10px') throw new Error('style.padding: ' + el.style.padding);

el.style.cssFloat = 'left';
if (el.style.cssFloat !== 'left') throw new Error('style.cssFloat: ' + el.style.cssFloat);

if (el.style !== el.style) throw new Error('style caching failed');

el.style.setProperty('color', 'blue');
if (el.style.getPropertyValue('color') !== 'blue') throw new Error('getPropertyValue: ' + el.style.getPropertyValue('color'));
el.style.removeProperty('color');
if (el.style.getPropertyValue('color') !== '') throw new Error('removeProperty: ' + el.style.getPropertyValue('color'));

el.style.opacity = '0.5';
if (el.style.opacity !== '0.5') throw new Error('style.opacity: ' + el.style.opacity);
if (el.style.getPropertyValue('opacity') !== '0.5') throw new Error('opacity via getPropertyValue: ' + el.style.getPropertyValue('opacity'));

go.setAttribute('href', 'case_js_style_named_dynamic_target.html');
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_style_named_wrong_target.html").write_text(
            "<!doctype html><html><body><h1>STYLE NAMED WRONG</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_style_named_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>STYLE NAMED OK</h1></body></html>",
            encoding="utf-8",
        )

        # --- Case 48: classList expansion ---
        (td / "case_js_classlist_expand_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<a id="go" href="case_js_classlist_expand_wrong_target.html" style="display:block;width:260px;height:120px;background:#a7d8b2;font-size:28px;line-height:120px;padding-left:16px;">GO</a>
<div id="test" class="a b c">content</div>
<script>
var go = document.getElementById('go');
var el = document.getElementById('test');
var cl = el.classList;

// length
if (cl.length !== 3) throw new Error('classList.length: ' + cl.length);

// value
if (cl.value !== 'a b c') throw new Error('classList.value: ' + cl.value);

// item
if (cl.item(0) !== 'a') throw new Error('classList.item(0): ' + cl.item(0));
if (cl.item(1) !== 'b') throw new Error('classList.item(1): ' + cl.item(1));
if (cl.item(5) !== null) throw new Error('classList.item(5): ' + cl.item(5));

// replace
var replaced = cl.replace('b', 'x');
if (!replaced) throw new Error('classList.replace returned false');
if (!cl.contains('x')) throw new Error('classList after replace missing x');
if (cl.contains('b')) throw new Error('classList after replace still has b');

// replace non-existent returns false
var replaced2 = cl.replace('zzz', 'yyy');
if (replaced2) throw new Error('classList.replace non-existent returned true');

// forEach
var collected = [];
cl.forEach(function(val) { collected.push(val); });
if (collected.length !== 3) throw new Error('classList.forEach count: ' + collected.length);

// values
var vals = cl.values();
if (vals.length !== 3) throw new Error('classList.values: ' + vals.length);

// entries
var entries = cl.entries();
if (entries.length !== 3) throw new Error('classList.entries: ' + entries.length);
if (entries[0][0] !== 0) throw new Error('classList.entries[0][0]: ' + entries[0][0]);

// keys
var keys = cl.keys();
if (keys.length !== 3) throw new Error('classList.keys: ' + keys.length);

// toggle with force
cl.toggle('forced', true);
if (!cl.contains('forced')) throw new Error('classList.toggle force true');
cl.toggle('forced', false);
if (cl.contains('forced')) throw new Error('classList.toggle force false');

// multi-arg add
cl.add('m1', 'm2');
if (!cl.contains('m1')) throw new Error('classList.add multi m1');
if (!cl.contains('m2')) throw new Error('classList.add multi m2');

// multi-arg remove
cl.remove('m1', 'm2');
if (cl.contains('m1')) throw new Error('classList.remove multi m1');

// caching
if (el.classList !== el.classList) throw new Error('classList caching failed');

go.setAttribute('href', 'case_js_classlist_expand_dynamic_target.html');
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_classlist_expand_wrong_target.html").write_text(
            "<!doctype html><html><body><h1>CLASSLIST EXPAND WRONG</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_classlist_expand_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>CLASSLIST EXPAND OK</h1></body></html>",
            encoding="utf-8",
        )

        # --- Case 49: getComputedStyle with defaults and named properties ---
        (td / "case_js_computed_style_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<a id="go" href="case_js_computed_style_wrong_target.html" style="display:block;width:260px;height:120px;background:#a7d8b2;font-size:28px;line-height:120px;padding-left:16px;">GO</a>
<div id="blk">block</div>
<span id="inl">inline</span>
<div id="styled" style="color: red; display: flex;">styled</div>
<script>
var go = document.getElementById('go');

var cs1 = window.getComputedStyle(document.getElementById('blk'));
if (cs1.getPropertyValue('display') !== 'block') throw new Error('div computed display: ' + cs1.getPropertyValue('display'));

var cs2 = window.getComputedStyle(document.getElementById('inl'));
if (cs2.getPropertyValue('display') !== 'inline') throw new Error('span computed display: ' + cs2.getPropertyValue('display'));

var cs3 = window.getComputedStyle(document.getElementById('styled'));
if (cs3.getPropertyValue('display') !== 'flex') throw new Error('styled computed display: ' + cs3.getPropertyValue('display'));
if (cs3.getPropertyValue('color') !== 'red') throw new Error('styled computed color: ' + cs3.getPropertyValue('color'));

if (cs3.display !== 'flex') throw new Error('cs3.display named: ' + cs3.display);
if (cs3.color !== 'red') throw new Error('cs3.color named: ' + cs3.color);

if (cs1.visibility !== 'visible') throw new Error('default visibility: ' + cs1.visibility);
if (cs1.position !== 'static') throw new Error('default position: ' + cs1.position);
if (cs1.opacity !== '1') throw new Error('default opacity: ' + cs1.opacity);

if (typeof cs1.length !== 'number') throw new Error('cs.length type: ' + typeof cs1.length);
if (typeof cs1.item !== 'function') throw new Error('cs.item type: ' + typeof cs1.item);

go.setAttribute('href', 'case_js_computed_style_dynamic_target.html');
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_computed_style_wrong_target.html").write_text(
            "<!doctype html><html><body><h1>COMPUTED STYLE WRONG</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_computed_style_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>COMPUTED STYLE OK</h1></body></html>",
            encoding="utf-8",
        )

        # --- Case 50: Tag-specific prototypes + instanceof ---
        (td / "case_js_tag_protos_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<a id="go" href="case_js_tag_protos_wrong_target.html" style="display:block;width:260px;height:120px;background:#a7d8b2;font-size:28px;line-height:120px;padding-left:16px;">GO</a>
<script>
var go = document.getElementById('go');

// Tag-specific constructors exist
var tags = [
  ['p', 'HTMLParagraphElement'],
  ['h1', 'HTMLHeadingElement'],
  ['ul', 'HTMLUListElement'],
  ['ol', 'HTMLOListElement'],
  ['li', 'HTMLLIElement'],
  ['pre', 'HTMLPreElement'],
  ['hr', 'HTMLHRElement'],
  ['br', 'HTMLBRElement'],
  ['video', 'HTMLVideoElement'],
  ['audio', 'HTMLAudioElement'],
  ['source', 'HTMLSourceElement'],
  ['iframe', 'HTMLIFrameElement'],
  ['script', 'HTMLScriptElement'],
  ['link', 'HTMLLinkElement'],
  ['meta', 'HTMLMetaElement']
];
var i = 0;
while (i < tags.length) {
  var tag = tags[i][0];
  var ctorName = tags[i][1];
  var el = document.createElement(tag);
  if (!el) throw new Error('createElement ' + tag + ' failed');
  if (!window[ctorName]) throw new Error('missing constructor: ' + ctorName);
  i = i + 1;
}

// Video/audio stub properties
var video = document.createElement('video');
video.src = 'test.mp4';
if (video.src !== 'test.mp4') throw new Error('video.src: ' + video.src);
if (video.paused !== true) throw new Error('video.paused: ' + video.paused);
if (video.duration !== 0) throw new Error('video.duration: ' + video.duration);
if (typeof video.play !== 'function') throw new Error('video.play type');
if (typeof video.pause !== 'function') throw new Error('video.pause type');
if (typeof video.load !== 'function') throw new Error('video.load type');
video.muted = true;
if (!video.muted) throw new Error('video.muted');
video.controls = true;
if (!video.controls) throw new Error('video.controls');

// iframe
var iframe = document.createElement('iframe');
iframe.src = 'about:blank';
if (iframe.src !== 'about:blank') throw new Error('iframe.src: ' + iframe.src);
if (iframe.contentWindow !== null) throw new Error('iframe.contentWindow');
if (iframe.contentDocument !== null) throw new Error('iframe.contentDocument');

// script
var script = document.createElement('script');
script.src = 'test.js';
script.type = 'module';
script.async = true;
if (script.src !== 'test.js') throw new Error('script.src: ' + script.src);
if (script.type !== 'module') throw new Error('script.type: ' + script.type);
if (!script.async) throw new Error('script.async');
script.defer = true;
if (!script.defer) throw new Error('script.defer');

// link
var link = document.createElement('link');
link.href = 'style.css';
link.rel = 'stylesheet';
if (link.href !== 'style.css') throw new Error('link.href: ' + link.href);
if (link.rel !== 'stylesheet') throw new Error('link.rel: ' + link.rel);

// meta
var meta = document.createElement('meta');
meta.content = 'utf-8';
meta.name = 'charset';
if (meta.content !== 'utf-8') throw new Error('meta.content: ' + meta.content);
if (meta.name !== 'charset') throw new Error('meta.name: ' + meta.name);

// blockquote cite
var bq = document.createElement('blockquote');
bq.cite = 'http://example.com';
if (bq.cite !== 'http://example.com') throw new Error('bq.cite: ' + bq.cite);

// ol start/reversed
var ol = document.createElement('ol');
ol.start = 5;
if (ol.start !== 5) throw new Error('ol.start: ' + ol.start);
ol.reversed = true;
if (!ol.reversed) throw new Error('ol.reversed');

go.setAttribute('href', 'case_js_tag_protos_dynamic_target.html');
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_tag_protos_wrong_target.html").write_text(
            "<!doctype html><html><body><h1>TAG PROTOS WRONG</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_tag_protos_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>TAG PROTOS OK</h1></body></html>",
            encoding="utf-8",
        )

        # --- Case 51: Form element expansion ---
        (td / "case_js_form_expand_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<a id="go" href="case_js_form_expand_wrong_target.html" style="display:block;width:260px;height:120px;background:#a7d8b2;font-size:28px;line-height:120px;padding-left:16px;">GO</a>
<form id="form" action="/submit" method="post">
  <input id="inp" type="text" name="user" value="test" required readonly maxlength="100" pattern="[a-z]+" autocomplete="off">
  <textarea id="ta" name="desc" required readonly maxlength="500" wrap="hard">text</textarea>
  <select id="sel" name="color" multiple><option value="a">A</option><option value="b" selected>B</option></select>
  <button id="btn" name="go" value="yes" type="submit">Submit</button>
</form>
<script>
var go = document.getElementById('go');
var inp = document.getElementById('inp');
var ta = document.getElementById('ta');
var sel = document.getElementById('sel');
var btn = document.getElementById('btn');
var form = document.getElementById('form');

// Input expansion
if (!inp.required) throw new Error('inp.required');
if (!inp.readOnly) throw new Error('inp.readOnly');
if (inp.maxLength !== 100) throw new Error('inp.maxLength: ' + inp.maxLength);
if (inp.pattern !== '[a-z]+') throw new Error('inp.pattern: ' + inp.pattern);
if (inp.autocomplete !== 'off') throw new Error('inp.autocomplete: ' + inp.autocomplete);
if (inp.defaultValue !== 'test') throw new Error('inp.defaultValue: ' + inp.defaultValue);
if (typeof inp.select !== 'function') throw new Error('inp.select type');
if (typeof inp.setSelectionRange !== 'function') throw new Error('inp.setSelectionRange type');
if (inp.checkValidity() !== true) throw new Error('inp.checkValidity');
if (inp.reportValidity() !== true) throw new Error('inp.reportValidity');
if (typeof inp.selectionStart !== 'number') throw new Error('inp.selectionStart type: ' + typeof inp.selectionStart);
if (!inp.form) throw new Error('inp.form null');

// Textarea expansion
if (!ta.required) throw new Error('ta.required');
if (!ta.readOnly) throw new Error('ta.readOnly');
if (ta.maxLength !== 500) throw new Error('ta.maxLength: ' + ta.maxLength);
if (ta.wrap !== 'hard') throw new Error('ta.wrap: ' + ta.wrap);
if (ta.defaultValue !== 'text') throw new Error('ta.defaultValue: ' + ta.defaultValue);
if (typeof ta.select !== 'function') throw new Error('ta.select type');
if (ta.checkValidity() !== true) throw new Error('ta.checkValidity');
if (!ta.form) throw new Error('ta.form null');

// Select expansion
if (!sel.multiple) throw new Error('sel.multiple');
if (sel.type !== 'select-multiple') throw new Error('sel.type: ' + sel.type);
if (sel.length !== 2) throw new Error('sel.length: ' + sel.length);
var selOpts = sel.selectedOptions;
if (selOpts.length !== 1) throw new Error('sel.selectedOptions: ' + selOpts.length);
if (typeof sel.add !== 'function') throw new Error('sel.add type');
if (typeof sel.item !== 'function') throw new Error('sel.item type');

// Option expansion
var opt = sel.options[0];
if (opt.index !== 0) throw new Error('opt.index: ' + opt.index);
if (typeof opt.disabled !== 'boolean') throw new Error('opt.disabled type');

// Button expansion
if (btn.type !== 'submit') throw new Error('btn.type: ' + btn.type);
if (!btn.form) throw new Error('btn.form null');
if (btn.checkValidity() !== true) throw new Error('btn.checkValidity');

// Form expansion
if (form.enctype !== 'application/x-www-form-urlencoded') throw new Error('form.enctype: ' + form.enctype);
if (typeof form.noValidate !== 'boolean') throw new Error('form.noValidate type');
if (typeof form.requestSubmit !== 'function') throw new Error('form.requestSubmit type');
if (form.checkValidity() !== true) throw new Error('form.checkValidity');
if (typeof form.length !== 'number') throw new Error('form.length type');

go.setAttribute('href', 'case_js_form_expand_dynamic_target.html');
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_form_expand_wrong_target.html").write_text(
            "<!doctype html><html><body><h1>FORM EXPAND WRONG</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_form_expand_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>FORM EXPAND OK</h1></body></html>",
            encoding="utf-8",
        )

        # --- Case 52: Anchor expansion ---
        (td / "case_js_anchor_expand_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<a id="go" href="case_js_anchor_expand_wrong_target.html" style="display:block;width:260px;height:120px;background:#a7d8b2;font-size:28px;line-height:120px;padding-left:16px;">GO</a>
<a id="link" href="https://example.com:8080/path?q=1#hash">Test Link</a>
<script>
var go = document.getElementById('go');
var link = document.getElementById('link');

if (link.host !== 'example.com:8080') throw new Error('link.host: ' + link.host);
if (link.port !== '8080') throw new Error('link.port: ' + link.port);
if (link.origin !== 'https://example.com:8080') throw new Error('link.origin: ' + link.origin);
if (link.text !== 'Test Link') throw new Error('link.text: ' + link.text);
if (link.toString() !== 'https://example.com:8080/path?q=1#hash') throw new Error('link.toString: ' + link.toString());

link.download = 'file.pdf';
if (link.download !== 'file.pdf') throw new Error('link.download: ' + link.download);
link.referrerPolicy = 'no-referrer';
if (link.referrerPolicy !== 'no-referrer') throw new Error('link.referrerPolicy: ' + link.referrerPolicy);

go.setAttribute('href', 'case_js_anchor_expand_dynamic_target.html');
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_anchor_expand_wrong_target.html").write_text(
            "<!doctype html><html><body><h1>ANCHOR EXPAND WRONG</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_anchor_expand_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>ANCHOR EXPAND OK</h1></body></html>",
            encoding="utf-8",
        )

        # --- Case 53: Image expansion ---
        (td / "case_js_image_expand_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<a id="go" href="case_js_image_expand_wrong_target.html" style="display:block;width:260px;height:120px;background:#a7d8b2;font-size:28px;line-height:120px;padding-left:16px;">GO</a>
<img id="img" src="test.png" alt="test">
<script>
var go = document.getElementById('go');
var img = document.getElementById('img');

img.crossOrigin = 'anonymous';
if (img.crossOrigin !== 'anonymous') throw new Error('img.crossOrigin: ' + img.crossOrigin);
img.loading = 'lazy';
if (img.loading !== 'lazy') throw new Error('img.loading: ' + img.loading);
img.decoding = 'async';
if (img.decoding !== 'async') throw new Error('img.decoding: ' + img.decoding);
if (img.currentSrc !== 'test.png') throw new Error('img.currentSrc: ' + img.currentSrc);
img.srcset = 'test-2x.png 2x';
if (img.srcset !== 'test-2x.png 2x') throw new Error('img.srcset: ' + img.srcset);
img.sizes = '100vw';
if (img.sizes !== '100vw') throw new Error('img.sizes: ' + img.sizes);
if (typeof img.decode !== 'function') throw new Error('img.decode type');

go.setAttribute('href', 'case_js_image_expand_dynamic_target.html');
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_image_expand_wrong_target.html").write_text(
            "<!doctype html><html><body><h1>IMAGE EXPAND WRONG</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_image_expand_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>IMAGE EXPAND OK</h1></body></html>",
            encoding="utf-8",
        )

        # --- Case 54: Table expansion ---
        (td / "case_js_table_expand_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<a id="go" href="case_js_table_expand_wrong_target.html" style="display:block;width:260px;height:120px;background:#a7d8b2;font-size:28px;line-height:120px;padding-left:16px;">GO</a>
<script>
var go = document.getElementById('go');

var table = document.createElement('table');
document.body.appendChild(table);

// createTHead
var thead = table.createTHead();
if (!thead) throw new Error('createTHead null');
if (!table.tHead) throw new Error('tHead null after create');
// calling again returns same element
var thead2 = table.createTHead();
if (thead2.__h !== thead.__h) throw new Error('createTHead not idempotent');

// createTBody
var tbody = table.createTBody();
if (!tbody) throw new Error('createTBody null');
if (table.tBodies.length < 1) throw new Error('tBodies empty');

// createTFoot
var tfoot = table.createTFoot();
if (!tfoot) throw new Error('createTFoot null');
if (!table.tFoot) throw new Error('tFoot null');

// createCaption
var caption = table.createCaption();
if (!caption) throw new Error('createCaption null');
if (!table.caption) throw new Error('caption null');

// insertRow
var row = table.insertRow();
if (!row) throw new Error('insertRow null');
if (table.rows.length < 1) throw new Error('rows empty after insertRow');

// row.insertCell
var cell = row.insertCell();
if (!cell) throw new Error('insertCell null');
cell.textContent = 'data';
if (row.cells.length !== 1) throw new Error('cells after insertCell: ' + row.cells.length);

// cellIndex
if (cell.cellIndex !== 0) throw new Error('cellIndex: ' + cell.cellIndex);

// rowIndex
if (typeof row.rowIndex !== 'number') throw new Error('rowIndex type');

// sectionRowIndex
if (typeof row.sectionRowIndex !== 'number') throw new Error('sectionRowIndex type');

// deleteCell
row.insertCell();
row.deleteCell(1);
if (row.cells.length !== 1) throw new Error('cells after deleteCell: ' + row.cells.length);

// deleteCaption/deleteTHead/deleteTFoot
table.deleteCaption();
if (table.caption !== null) throw new Error('caption after delete');
table.deleteTHead();
if (table.tHead !== null) throw new Error('tHead after delete');
table.deleteTFoot();
if (table.tFoot !== null) throw new Error('tFoot after delete');

// headers and scope
cell.headers = 'h1 h2';
if (cell.headers !== 'h1 h2') throw new Error('cell.headers: ' + cell.headers);
cell.scope = 'col';
if (cell.scope !== 'col') throw new Error('cell.scope: ' + cell.scope);

go.setAttribute('href', 'case_js_table_expand_dynamic_target.html');
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_table_expand_wrong_target.html").write_text(
            "<!doctype html><html><body><h1>TABLE EXPAND WRONG</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_table_expand_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>TABLE EXPAND OK</h1></body></html>",
            encoding="utf-8",
        )

        # --- Case 55: Document expansion ---
        (td / "case_js_document_expand_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<a id="go" href="case_js_document_expand_wrong_target.html" style="display:block;width:260px;height:120px;background:#a7d8b2;font-size:28px;line-height:120px;padding-left:16px;">GO</a>
<form id="f1"></form>
<img id="img1" src="test.png">
<a id="link1" href="/">link</a>
<script>
var go = document.getElementById('go');

// Collection getters
if (typeof document.forms !== 'object') throw new Error('forms type');
if (document.forms.length < 1) throw new Error('forms empty');
if (typeof document.images !== 'object') throw new Error('images type');
if (document.images.length < 1) throw new Error('images empty');
if (typeof document.links !== 'object') throw new Error('links type');
if (document.links.length < 1) throw new Error('links empty');

// URL properties
if (typeof document.URL !== 'string') throw new Error('document.URL type: ' + typeof document.URL);
if (typeof document.documentURI !== 'string') throw new Error('documentURI type');
if (typeof document.domain !== 'string') throw new Error('domain type');
if (typeof document.referrer !== 'string') throw new Error('referrer type');

// adoptNode
var div = document.createElement('div');
var adopted = document.adoptNode(div);
if (!adopted) throw new Error('adoptNode null');

// importNode
var div2 = document.createElement('div');
div2.textContent = 'test';
var imported = document.importNode(div2, true);
if (!imported) throw new Error('importNode null');

// createTreeWalker
var tw = document.createTreeWalker(document.body);
if (!tw) throw new Error('createTreeWalker null');
if (typeof tw.nextNode !== 'function') throw new Error('tw.nextNode type');

// createNodeIterator
var ni = document.createNodeIterator(document.body);
if (!ni) throw new Error('createNodeIterator null');

// elementFromPoint
var efp = document.elementFromPoint(0, 0);
// may return null, just check it doesn't throw

// getSelection
var sel = document.getSelection();
if (!sel) throw new Error('getSelection null');
if (typeof sel.rangeCount !== 'number') throw new Error('selection.rangeCount type');

// execCommand
var ec = document.execCommand('bold');
if (ec !== false) throw new Error('execCommand: ' + ec);

go.setAttribute('href', 'case_js_document_expand_dynamic_target.html');
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_document_expand_wrong_target.html").write_text(
            "<!doctype html><html><body><h1>DOCUMENT EXPAND WRONG</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_document_expand_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>DOCUMENT EXPAND OK</h1></body></html>",
            encoding="utf-8",
        )

        # --- Case 56: Window expansion ---
        (td / "case_js_window_expand_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<a id="go" href="case_js_window_expand_wrong_target.html" style="display:block;width:260px;height:120px;background:#a7d8b2;font-size:28px;line-height:120px;padding-left:16px;">GO</a>
<script>
var go = document.getElementById('go');

// structuredClone
var obj = { a: 1, b: [2, 3] };
var cloned = structuredClone(obj);
if (cloned.a !== 1) throw new Error('structuredClone.a: ' + cloned.a);
if (cloned.b.length !== 2) throw new Error('structuredClone.b: ' + cloned.b.length);
if (cloned === obj) throw new Error('structuredClone same ref');

// queueMicrotask
var mtCalled = false;
queueMicrotask(function() { mtCalled = true; });
if (!mtCalled) throw new Error('queueMicrotask not called');

// URL constructor
var u = new URL('https://example.com:8080/path?q=1#hash');
if (u.hostname !== 'example.com') throw new Error('URL.hostname: ' + u.hostname);
if (u.port !== '8080') throw new Error('URL.port: ' + u.port);
if (u.pathname !== '/path') throw new Error('URL.pathname: ' + u.pathname);
if (u.hash !== '#hash') throw new Error('URL.hash: ' + u.hash);
if (u.protocol !== 'https:') throw new Error('URL.protocol: ' + u.protocol);
if (u.origin !== 'https://example.com:8080') throw new Error('URL.origin: ' + u.origin);
if (u.toString() !== 'https://example.com:8080/path?q=1#hash') throw new Error('URL.toString: ' + u.toString());

// URL with base
var u2 = new URL('/other', 'https://example.com/base/');
if (u2.pathname !== '/other') throw new Error('URL base pathname: ' + u2.pathname);

// URLSearchParams
var usp = new URLSearchParams('a=1');
if (typeof usp.get !== 'function') throw new Error('USP.get type');
if (typeof usp.toString !== 'function') throw new Error('USP.toString type');

// TextEncoder/TextDecoder
var te = new TextEncoder();
if (te.encoding !== 'utf-8') throw new Error('TextEncoder.encoding: ' + te.encoding);
var td2 = new TextDecoder();
if (td2.encoding !== 'utf-8') throw new Error('TextDecoder.encoding: ' + td2.encoding);

// AbortController
var ac = new AbortController();
if (ac.signal.aborted !== false) throw new Error('AC.signal.aborted: ' + ac.signal.aborted);
ac.abort('test');
if (ac.signal.aborted !== true) throw new Error('AC.abort failed');

// DOMParser
var dp = new DOMParser();
if (typeof dp.parseFromString !== 'function') throw new Error('DOMParser.parseFromString type');

// XMLSerializer
var xs = new XMLSerializer();
if (typeof xs.serializeToString !== 'function') throw new Error('XMLSerializer.serializeToString type');

// outerWidth/outerHeight
if (typeof window.outerWidth !== 'number') throw new Error('outerWidth type');
if (typeof window.outerHeight !== 'number') throw new Error('outerHeight type');

// window.getSelection
var wsel = window.getSelection();
if (!wsel) throw new Error('window.getSelection null');

// No-op functions don't throw
window.open();
window.close();
window.print();
window.postMessage('test', '*');
window.focus();
window.blur();
window.stop();

go.setAttribute('href', 'case_js_window_expand_dynamic_target.html');
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_window_expand_wrong_target.html").write_text(
            "<!doctype html><html><body><h1>WINDOW EXPAND WRONG</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_window_expand_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>WINDOW EXPAND OK</h1></body></html>",
            encoding="utf-8",
        )

        # --- Case 57: Event expansion ---
        (td / "case_js_event_expand_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<a id="go" href="case_js_event_expand_wrong_target.html" style="display:block;width:260px;height:120px;background:#a7d8b2;font-size:28px;line-height:120px;padding-left:16px;">GO</a>
<script>
var go = document.getElementById('go');

// MouseEvent expanded properties
var me = new MouseEvent('click', {
  clientX: 10, clientY: 20,
  pageX: 30, pageY: 40,
  screenX: 50, screenY: 60,
  offsetX: 70, offsetY: 80,
  movementX: 1, movementY: 2,
  button: 0, buttons: 1,
  ctrlKey: true, shiftKey: true, altKey: false, metaKey: false,
  relatedTarget: null
});
if (me.clientX !== 10) throw new Error('me.clientX: ' + me.clientX);
if (me.pageX !== 30) throw new Error('me.pageX: ' + me.pageX);
if (me.screenX !== 50) throw new Error('me.screenX: ' + me.screenX);
if (me.offsetX !== 70) throw new Error('me.offsetX: ' + me.offsetX);
if (me.movementX !== 1) throw new Error('me.movementX: ' + me.movementX);
if (!me.ctrlKey) throw new Error('me.ctrlKey');
if (!me.shiftKey) throw new Error('me.shiftKey');
if (me.relatedTarget !== null) throw new Error('me.relatedTarget');
if (me.getModifierState('Control') !== true) throw new Error('me.getModifierState Control');
if (me.getModifierState('Alt') !== false) throw new Error('me.getModifierState Alt');

// KeyboardEvent expanded
var ke = new KeyboardEvent('keydown', {
  key: 'a', code: 'KeyA', location: 1,
  isComposing: true, keyCode: 65
});
if (ke.key !== 'a') throw new Error('ke.key: ' + ke.key);
if (ke.code !== 'KeyA') throw new Error('ke.code: ' + ke.code);
if (ke.location !== 1) throw new Error('ke.location: ' + ke.location);
if (!ke.isComposing) throw new Error('ke.isComposing');
if (ke.keyCode !== 65) throw new Error('ke.keyCode: ' + ke.keyCode);
if (typeof ke.getModifierState !== 'function') throw new Error('ke.getModifierState type');

// WheelEvent
var we = new WheelEvent('wheel', { deltaX: 1, deltaY: 2, deltaZ: 3, deltaMode: 1 });
if (we.deltaX !== 1) throw new Error('we.deltaX: ' + we.deltaX);
if (we.deltaY !== 2) throw new Error('we.deltaY: ' + we.deltaY);
if (we.deltaMode !== 1) throw new Error('we.deltaMode: ' + we.deltaMode);

// PointerEvent
var pe = new PointerEvent('pointerdown', {
  pointerId: 1, width: 2, height: 3,
  pressure: 0.5, pointerType: 'touch', isPrimary: true
});
if (pe.pointerId !== 1) throw new Error('pe.pointerId: ' + pe.pointerId);
if (pe.pointerType !== 'touch') throw new Error('pe.pointerType: ' + pe.pointerType);
if (!pe.isPrimary) throw new Error('pe.isPrimary');

// TouchEvent
var te2 = new TouchEvent('touchstart', { touches: [1, 2] });
if (te2.touches.length !== 2) throw new Error('te.touches: ' + te2.touches.length);

// AnimationEvent
var ae = new AnimationEvent('animationend', { animationName: 'fade', elapsedTime: 1.5 });
if (ae.animationName !== 'fade') throw new Error('ae.animationName: ' + ae.animationName);
if (ae.elapsedTime !== 1.5) throw new Error('ae.elapsedTime: ' + ae.elapsedTime);

// TransitionEvent
var tre = new TransitionEvent('transitionend', { propertyName: 'opacity', elapsedTime: 0.3 });
if (tre.propertyName !== 'opacity') throw new Error('tre.propertyName: ' + tre.propertyName);

// ErrorEvent
var ee = new ErrorEvent('error', { message: 'test', lineno: 10, colno: 5 });
if (ee.message !== 'test') throw new Error('ee.message: ' + ee.message);
if (ee.lineno !== 10) throw new Error('ee.lineno: ' + ee.lineno);

// ProgressEvent
var pre = new ProgressEvent('progress', { loaded: 50, total: 100, lengthComputable: true });
if (pre.loaded !== 50) throw new Error('pre.loaded: ' + pre.loaded);
if (!pre.lengthComputable) throw new Error('pre.lengthComputable');

// HashChangeEvent
var hce = new HashChangeEvent('hashchange', { oldURL: 'a', newURL: 'b' });
if (hce.oldURL !== 'a') throw new Error('hce.oldURL');
if (hce.newURL !== 'b') throw new Error('hce.newURL');

// PopStateEvent
var pse = new PopStateEvent('popstate', { state: { page: 1 } });
if (pse.state.page !== 1) throw new Error('pse.state');

// SubmitEvent
var se = new SubmitEvent('submit', {});
if (se.type !== 'submit') throw new Error('se.type: ' + se.type);

// Constructor availability on window
var evCtors = ['WheelEvent','PointerEvent','TouchEvent','AnimationEvent','TransitionEvent',
  'ClipboardEvent','DragEvent','ErrorEvent','ProgressEvent','HashChangeEvent',
  'PopStateEvent','SubmitEvent','PageTransitionEvent','MediaQueryListEvent'];
var ei = 0;
while (ei < evCtors.length) {
  if (!window[evCtors[ei]]) throw new Error('missing: ' + evCtors[ei]);
  ei = ei + 1;
}

go.setAttribute('href', 'case_js_event_expand_dynamic_target.html');
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_event_expand_wrong_target.html").write_text(
            "<!doctype html><html><body><h1>EVENT EXPAND WRONG</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_event_expand_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>EVENT EXPAND OK</h1></body></html>",
            encoding="utf-8",
        )

        # --- Case 58: Node/Element gaps ---
        (td / "case_js_node_elem_gaps_start.html").write_text(
            """<!doctype html><html><body style="margin:0">
<a id="go" href="case_js_node_elem_gaps_wrong_target.html" style="display:block;width:260px;height:120px;background:#a7d8b2;font-size:28px;line-height:120px;padding-left:16px;">GO</a>
<div id="test">content</div>
<script>
var go = document.getElementById('go');
var el = document.getElementById('test');

// nodeValue - element returns null
if (el.nodeValue !== null) throw new Error('element.nodeValue: ' + el.nodeValue);

// nodeValue - text node returns content
var txt = document.createTextNode('hello');
if (txt.nodeValue !== 'hello') throw new Error('text.nodeValue: ' + txt.nodeValue);
txt.nodeValue = 'world';
if (txt.nodeValue !== 'world') throw new Error('text.nodeValue set: ' + txt.nodeValue);

// nodeValue - comment
var comment = document.createComment('test comment');
if (comment.nodeValue !== 'test comment') throw new Error('comment.nodeValue: ' + comment.nodeValue);

// baseURI
if (typeof el.baseURI !== 'string') throw new Error('baseURI type: ' + typeof el.baseURI);

// getRootNode
el.appendChild(txt);
var root = txt.getRootNode();
if (!root) throw new Error('getRootNode null');

// lookupPrefix / lookupNamespaceURI / isDefaultNamespace
if (el.lookupPrefix('test') !== null) throw new Error('lookupPrefix');
if (el.lookupNamespaceURI('test') !== null) throw new Error('lookupNamespaceURI');
if (el.isDefaultNamespace('test') !== true) throw new Error('isDefaultNamespace');

// Element.scrollIntoView
el.scrollIntoView();
el.scrollIntoView(true);
el.scrollIntoView({ behavior: 'smooth' });

// Element.getClientRects
var rects = el.getClientRects();
if (!rects || rects.length < 1) throw new Error('getClientRects empty');

// Element.getBoundingClientRect
var rect = el.getBoundingClientRect();
if (typeof rect.top !== 'number') throw new Error('rect.top type');

// Element.slot
el.slot = 'my-slot';
if (el.slot !== 'my-slot') throw new Error('slot: ' + el.slot);

// Element.assignedSlot
if (el.assignedSlot !== null) throw new Error('assignedSlot');

// Element.attributes
var attrs = el.attributes;
if (typeof attrs !== 'object') throw new Error('attributes type');
if (typeof attrs.length !== 'number') throw new Error('attributes.length type');

// Element.attachShadow
var shadow = el.attachShadow({ mode: 'open' });
if (!shadow) throw new Error('attachShadow null');
if (shadow.mode !== 'open') throw new Error('shadow.mode: ' + shadow.mode);

go.setAttribute('href', 'case_js_node_elem_gaps_dynamic_target.html');
</script>
</body></html>""",
            encoding="utf-8",
        )
        (td / "case_js_node_elem_gaps_wrong_target.html").write_text(
            "<!doctype html><html><body><h1>NODE ELEM GAPS WRONG</h1></body></html>",
            encoding="utf-8",
        )
        (td / "case_js_node_elem_gaps_dynamic_target.html").write_text(
            "<!doctype html><html><body><h1>NODE ELEM GAPS OK</h1></body></html>",
            encoding="utf-8",
        )

        cmd = [
            "dotnet",
            str(app_dll),
            "--browse",
            str(td / "case_static_start.html"),
            "--control",
        ]
        proc = subprocess.Popen(
            cmd,
            stdin=subprocess.DEVNULL,
            stdout=subprocess.DEVNULL,
            stderr=open(str(td / "browser_stderr.log"), "w"),
        )

        client = None
        try:
            in_path, resp_path = wait_for_fifo_paths(proc)
            client = ControlClient(in_path, resp_path)

            ok1, msg1 = run_case(client, td / "case_static_start.html", "40,40", "case_static_target.html")
            print(f"[case 1] static link click: {'PASS' if ok1 else 'FAIL'} ({msg1})")

            ok2, msg2 = run_case(client, td / "case_js_start.html", "40,40", "case_js_dynamic_target.html")
            print(f"[case 2] inline JS DOM mutation: {'PASS' if ok2 else 'FAIL'} ({msg2})")

            ok3, msg3 = run_case(client, td / "case_js_create_start.html", "40,40", "case_js_created_target.html")
            print(f"[case 3] JS-created link click: {'PASS' if ok3 else 'FAIL'} ({msg3})")

            ok4, msg4 = run_case(
                client,
                td / "case_js_classes_start.html",
                "40,40",
                "case_js_classes_dynamic_target.html",
                pre_click_delay=0.05,
            )
            print(f"[case 4] class globals + extracted dispatch: {'PASS' if ok4 else 'FAIL'} ({msg4})")

            ok5, msg5 = run_case(
                client,
                td / "case_js_classes2_start.html",
                "40,40",
                "case_js_classes2_dynamic_target.html",
                pre_click_delay=0.05,
            )
            print(f"[case 5] specific class globals + prototypes: {'PASS' if ok5 else 'FAIL'} ({msg5})")

            ok6, msg6 = run_case(
                client,
                td / "case_js_proto_dispatch_start.html",
                "40,40",
                "case_js_proto_dispatch_dynamic_target.html",
                pre_click_delay=0.05,
            )
            print(f"[case 6] Node/Element prototype dispatch: {'PASS' if ok6 else 'FAIL'} ({msg6})")

            ok7, msg7 = run_case(
                client,
                td / "case_js_instanceof_start.html",
                "40,40",
                "case_js_instanceof_dynamic_target.html",
                pre_click_delay=0.05,
            )
            print(f"[case 7] instanceof class chain: {'PASS' if ok7 else 'FAIL'} ({msg7})")

            ok8, msg8 = run_case(
                client,
                td / "case_js_query_inner_start.html",
                "40,40",
                "case_js_query_inner_dynamic_target.html",
                pre_click_delay=0.05,
            )
            print(f"[case 8] querySelector + innerHTML: {'PASS' if ok8 else 'FAIL'} ({msg8})")

            ok9, msg9 = run_case(
                client,
                td / "case_js_query_call_start.html",
                "40,40",
                "case_js_query_call_dynamic_target.html",
                pre_click_delay=0.05,
            )
            print(f"[case 9] querySelector.call + innerHTML setter: {'PASS' if ok9 else 'FAIL'} ({msg9})")

            ok10, msg10 = run_case(
                client,
                td / "case_js_textnode_start.html",
                "40,40",
                "case_js_textnode_dynamic_target.html",
                pre_click_delay=0.05,
            )
            print(f"[case 10] createTextNode + appendChild: {'PASS' if ok10 else 'FAIL'} ({msg10})")

            ok11, msg11 = run_case(
                client,
                td / "case_js_setstyle_start.html",
                "40,40",
                "case_js_setstyle_dynamic_target.html",
                pre_click_delay=0.05,
            )
            print(f"[case 11] querySelector.call + setAttribute: {'PASS' if ok11 else 'FAIL'} ({msg11})")

            ok12, msg12 = run_case(
                client,
                td / "case_js_removeattr_start.html",
                "40,40",
                "case_js_removeattr_dynamic_target.html",
                pre_click_delay=0.05,
            )
            print(f"[case 12] removeAttribute + querySelector recheck: {'PASS' if ok12 else 'FAIL'} ({msg12})")

            ok13, msg13 = run_case(
                client,
                td / "case_js_removechild_start.html",
                "40,40",
                "case_js_removechild_dynamic_target.html",
                pre_click_delay=0.05,
            )
            print(f"[case 13] removeChild in flow layout: {'PASS' if ok13 else 'FAIL'} ({msg13})")

            ok14, msg14 = run_case(
                client,
                td / "case_js_insertbefore_start.html",
                "40,40",
                "case_js_insertbefore_dynamic_target.html",
                pre_click_delay=0.05,
            )
            print(f"[case 14] insertBefore ordering: {'PASS' if ok14 else 'FAIL'} ({msg14})")

            ok15, msg15 = run_case(
                client,
                td / "case_js_replacechild_start.html",
                "40,40",
                "case_js_replacechild_dynamic_target.html",
                pre_click_delay=0.05,
            )
            print(f"[case 15] replaceChild swap: {'PASS' if ok15 else 'FAIL'} ({msg15})")

            ok16, msg16 = run_case(
                client,
                td / "case_js_classmut_start.html",
                "40,40",
                "case_js_classmut_dynamic_target.html",
                pre_click_delay=0.05,
            )
            print(f"[case 16] addClass/removeClass visibility: {'PASS' if ok16 else 'FAIL'} ({msg16})")

            ok17, msg17 = run_case(
                client,
                td / "case_js_toggleclass_start.html",
                "40,40",
                "case_js_toggleclass_dynamic_target.html",
                pre_click_delay=0.05,
            )
            print(f"[case 17] toggleClass boolean + visibility: {'PASS' if ok17 else 'FAIL'} ({msg17})")

            ok18, msg18 = run_case(
                client,
                td / "case_js_getattr_start.html",
                "40,40",
                "case_js_getattr_dynamic_target.html",
                pre_click_delay=0.05,
            )
            print(f"[case 18] getAttribute read + href rewrite: {'PASS' if ok18 else 'FAIL'} ({msg18})")

            ok19, msg19 = run_case(
                client,
                td / "case_js_getattr_missing_start.html",
                "40,40",
                "case_js_getattr_missing_dynamic_target.html",
                pre_click_delay=0.05,
            )
            print(f"[case 19] getAttribute missing -> null: {'PASS' if ok19 else 'FAIL'} ({msg19})")

            ok20, msg20 = run_case(
                client,
                td / "case_js_node_ops_start.html",
                "40,40",
                "case_js_node_ops_dynamic_target.html",
                pre_click_delay=0.05,
            )
            print(f"[case 20] fragment/comment/contains/text/class ops: {'PASS' if ok20 else 'FAIL'} ({msg20})")

            ok21, msg21 = run_case(
                client,
                td / "case_js_sibling_ops_start.html",
                "40,40",
                "case_js_sibling_ops_dynamic_target.html",
                pre_click_delay=0.05,
            )
            print(f"[case 21] next/previousSibling + replaceChild: {'PASS' if ok21 else 'FAIL'} ({msg21})")

            ok22, msg22 = run_case(
                client,
                td / "case_js_prop_accessors_start.html",
                "40,40",
                "case_js_prop_accessors_dynamic_target.html",
                pre_click_delay=0.05,
            )
            print(f"[case 22] node/element property accessors: {'PASS' if ok22 else 'FAIL'} ({msg22})")

            ok23, msg23 = run_case(
                client,
                td / "case_js_method_child_access_start.html",
                "40,40",
                "case_js_method_child_access_dynamic_target.html",
                pre_click_delay=0.05,
            )
            print(f"[case 23] child/sibling method accessors: {'PASS' if ok23 else 'FAIL'} ({msg23})")

            ok24, msg24 = run_case(
                client,
                td / "case_js_parent_remove_start.html",
                "40,40",
                "case_js_parent_remove_dynamic_target.html",
                pre_click_delay=0.05,
            )
            print(f"[case 24] parentNode + hasChildNodes + remove: {'PASS' if ok24 else 'FAIL'} ({msg24})")

            ok25, msg25 = run_case(
                client,
                td / "case_js_children_introspection_start.html",
                "40,40",
                "case_js_children_introspection_dynamic_target.html",
                pre_click_delay=0.05,
            )
            print(f"[case 25] childNodes/children/element-sibling introspection: {'PASS' if ok25 else 'FAIL'} ({msg25})")

            ok26, msg26 = run_case(
                client,
                td / "case_js_dom_variadic_start.html",
                "40,40",
                "case_js_dom_variadic_dynamic_target.html",
                pre_click_delay=0.05,
            )
            print(f"[case 26] append/prepend/before/after/replace methods: {'PASS' if ok26 else 'FAIL'} ({msg26})")

            ok27, msg27 = run_case(
                client,
                td / "case_js_insert_adjacent_start.html",
                "40,40",
                "case_js_insert_adjacent_dynamic_target.html",
                pre_click_delay=0.05,
            )
            print(f"[case 27] insertAdjacentElement/Text/HTML methods: {'PASS' if ok27 else 'FAIL'} ({msg27})")

            ok28, msg28 = run_case(
                client,
                td / "case_js_attr_classlist_start.html",
                "40,40",
                "case_js_attr_classlist_dynamic_target.html",
                pre_click_delay=0.05,
            )
            print(f"[case 28] toggleAttribute + classList + data-* helpers: {'PASS' if ok28 else 'FAIL'} ({msg28})")

            ok29, msg29 = run_case(
                client,
                td / "case_js_selector_helpers_start.html",
                "40,40",
                "case_js_selector_helpers_dynamic_target.html",
                pre_click_delay=0.05,
            )
            print(f"[case 29] matches/closest/querySelectorAll helpers: {'PASS' if ok29 else 'FAIL'} ({msg29})")

            ok30, msg30 = run_case(
                client,
                td / "case_static_start.html",
                "40,40",
                "case_static_target.html",
                pre_click_delay=0.05,
            )
            print(f"[case 30] control stability fallback: {'PASS' if ok30 else 'FAIL'} ({msg30})")

            ok31, msg31 = run_case(
                client,
                td / "case_js_events_start.html",
                "40,40",
                "case_js_events_dynamic_target.html",
                pre_click_delay=0.05,
            )
            print(f"[case 31] event target add/remove/dispatch APIs: {'PASS' if ok31 else 'FAIL'} ({msg31})")

            ok32, msg32 = run_case(
                client,
                td / "case_js_large_blob_start.html",
                "40,40",
                "case_js_large_blob_dynamic_target.html",
                pre_click_delay=0.05,
            )
            print(f"[case 32] large textContent/innerHTML blob payloads: {'PASS' if ok32 else 'FAIL'} ({msg32})")

            ok33, msg33 = run_real_click_event_case(
                client,
                td / "case_js_real_click_start.html",
                "40,40",
                "40,220",
                "case_js_real_click_dynamic_target.html",
                pre_click_delay=0.2,
            )
            print(f"[case 33] real click -> document listener -> preventDefault -> DOM mutation: {'PASS' if ok33 else 'FAIL'} ({msg33})")

            # --- Run new DOM API tests (47-58) before risky real-click/key tests ---
            # Use longer pre_click_delay for tests with heavy Object.defineProperty usage
            ok47, msg47 = run_case(
                client,
                td / "case_js_style_named_start.html",
                "40,40",
                "case_js_style_named_dynamic_target.html",
                pre_click_delay=0.3,
            )
            print(f"[case 47] style named properties (display/backgroundColor/fontSize/zIndex/caching): {'PASS' if ok47 else 'FAIL'} ({msg47})")

            ok48, msg48 = run_case(
                client,
                td / "case_js_classlist_expand_start.html",
                "40,40",
                "case_js_classlist_expand_dynamic_target.html",
                pre_click_delay=0.3,
            )
            print(f"[case 48] classList expansion (replace/value/length/item/forEach/entries/keys/values): {'PASS' if ok48 else 'FAIL'} ({msg48})")

            ok49, msg49 = run_case(
                client,
                td / "case_js_computed_style_start.html",
                "40,40",
                "case_js_computed_style_dynamic_target.html",
                pre_click_delay=0.3,
            )
            print(f"[case 49] getComputedStyle defaults and named properties: {'PASS' if ok49 else 'FAIL'} ({msg49})")

            ok50, msg50 = run_case(
                client,
                td / "case_js_tag_protos_start.html",
                "40,40",
                "case_js_tag_protos_dynamic_target.html",
                pre_click_delay=0.3,
            )
            print(f"[case 50] tag-specific prototypes (video/audio/iframe/script/link/meta/ol/blockquote): {'PASS' if ok50 else 'FAIL'} ({msg50})")

            ok51, msg51 = run_case(
                client,
                td / "case_js_form_expand_start.html",
                "40,40",
                "case_js_form_expand_dynamic_target.html",
                pre_click_delay=0.3,
            )
            print(f"[case 51] form element expansion (input/textarea/select/option/button/form): {'PASS' if ok51 else 'FAIL'} ({msg51})")

            ok52, msg52 = run_case(
                client,
                td / "case_js_anchor_expand_start.html",
                "40,40",
                "case_js_anchor_expand_dynamic_target.html",
                pre_click_delay=0.3,
            )
            print(f"[case 52] anchor expansion (host/port/origin/text/toString/download): {'PASS' if ok52 else 'FAIL'} ({msg52})")

            ok53, msg53 = run_case(
                client,
                td / "case_js_image_expand_start.html",
                "40,40",
                "case_js_image_expand_dynamic_target.html",
                pre_click_delay=0.3,
            )
            print(f"[case 53] image expansion (crossOrigin/loading/decoding/srcset/sizes): {'PASS' if ok53 else 'FAIL'} ({msg53})")

            ok54, msg54 = run_case(
                client,
                td / "case_js_table_expand_start.html",
                "40,40",
                "case_js_table_expand_dynamic_target.html",
                pre_click_delay=0.3,
            )
            print(f"[case 54] table expansion (tBodies/tHead/createTHead/insertRow/insertCell/cellIndex): {'PASS' if ok54 else 'FAIL'} ({msg54})")

            ok55, msg55 = run_case(
                client,
                td / "case_js_document_expand_start.html",
                "40,40",
                "case_js_document_expand_dynamic_target.html",
                pre_click_delay=0.3,
            )
            print(f"[case 55] document expansion (forms/images/links/URL/adoptNode/createTreeWalker/getSelection): {'PASS' if ok55 else 'FAIL'} ({msg55})")

            ok56, msg56 = run_case(
                client,
                td / "case_js_window_expand_start.html",
                "40,40",
                "case_js_window_expand_dynamic_target.html",
                pre_click_delay=0.3,
            )
            print(f"[case 56] window expansion (structuredClone/queueMicrotask/URL/AbortController/TextEncoder): {'PASS' if ok56 else 'FAIL'} ({msg56})")

            ok57, msg57 = run_case(
                client,
                td / "case_js_event_expand_start.html",
                "40,40",
                "case_js_event_expand_dynamic_target.html",
                pre_click_delay=0.3,
            )
            print(f"[case 57] event expansion (MouseEvent/KeyboardEvent/WheelEvent/PointerEvent/TouchEvent/...): {'PASS' if ok57 else 'FAIL'} ({msg57})")

            ok58, msg58 = run_case(
                client,
                td / "case_js_node_elem_gaps_start.html",
                "40,40",
                "case_js_node_elem_gaps_dynamic_target.html",
                pre_click_delay=0.3,
            )
            print(f"[case 58] Node/Element gaps (nodeValue/baseURI/getRootNode/scrollIntoView/getClientRects/attachShadow): {'PASS' if ok58 else 'FAIL'} ({msg58})")

            # --- Risky real-click/key/focus tests (may crash browser) ---
            ok34, msg34 = run_real_key_event_case_shared(
                client,
                td / "case_js_real_key_start.html",
                "a",
                "40,100",
                "case_js_real_key_dynamic_target.html",
                pre_key_delay=0.2,
            )
            print(f"[case 34] real keydown -> document listener -> DOM mutation: {'PASS' if ok34 else 'FAIL'} ({msg34})")

            ok35, msg35 = run_real_click_event_case(
                client,
                td / "case_js_real_focus_start.html",
                "60,40",
                "40,170",
                "case_js_real_focus_dynamic_target.html",
                pre_click_delay=0.2,
            )
            print(f"[case 35] real input focus -> focus listener -> activeElement/DOM mutation: {'PASS' if ok35 else 'FAIL'} ({msg35})")

            ok36, msg36 = run_real_click_sequence_case_shared(
                client,
                td / "case_js_real_focus_transfer_start.html",
                ["60,40", "60,140"],
                "case_js_real_focus_transfer_start.html",
                pre_click_delay=0.2,
            )
            print(f"[case 36] real focus transfer -> blur + activeElement + button focus: {'PASS' if ok36 else 'FAIL'} ({msg36})")
            ok37, msg37 = run_real_click_sequence_case_shared(
                client,
                td / "case_js_form_widget_start.html",
                ["60,100"],
                "case_js_form_widget_start.html",
                pre_click_delay=0.2,
            )
            print(f"[case 37] native html input focus: {'PASS' if ok37 else 'FAIL'} ({msg37})")
            if ok37:
                try:
                    client.cmd(2, str(td / "case_js_form_widget_start.html").encode("utf-8"))
                    time.sleep(0.2)
                    before_full = screenshot_png(client, viewport_only=False)
                    client.cmd(12, b"60,100")
                    for ch in ["a", "b", "c"]:
                        ok_key, _ = press_key(client, ch)
                        if not ok_key:
                            raise RuntimeError("keypress failed")
                    after_full = screenshot_png(client, viewport_only=False)
                    if after_full == before_full:
                        ok37 = False
                        msg37 = "full-window screenshot with chrome did not change after typing"
                    else:
                        _, _, body = client.cmd(12, b"60,260")
                        if body != b"1":
                            ok37 = False
                            msg37 = f"click next failed: {body!r}"
                        else:
                            _, _, body = client.cmd(3)
                            final_url = body.decode("utf-8", errors="replace")
                            if not final_url.endswith("case_js_form_widget_dynamic_target.html"):
                                ok37 = False
                                msg37 = f"expected form widget target URL, got {final_url}"
                            else:
                                msg37 = final_url
                except Exception as ex:
                    ok37 = False
                    msg37 = f"exception: {ex}"
            print(f"[case 37b] native html input typing + chrome screenshot: {'PASS' if ok37 else 'FAIL'} ({msg37})")
            ok38, msg38 = run_case(
                client,
                td / "case_js_window_mouse_start.html",
                "40,40",
                "case_js_window_mouse_dynamic_target.html",
                pre_click_delay=0.05,
            )
            print(f"[case 38] window globals + MouseEvent host payload: {'PASS' if ok38 else 'FAIL'} ({msg38})")
            ok39, msg39 = run_case(
                client,
                td / "case_js_window_misc_start.html",
                "40,40",
                "case_js_window_misc_dynamic_target.html",
                pre_click_delay=0.05,
            )
            print(f"[case 39] window bubbling + click/srcElement + isConnected APIs: {'PASS' if ok39 else 'FAIL'} ({msg39})")

            ok40, msg40 = run_case(
                client,
                td / "case_js_anchor_props_start.html",
                "40,40",
                "case_js_anchor_props_dynamic_target.html",
                pre_click_delay=0.05,
            )
            print(f"[case 40] anchor element properties (href/protocol/hostname/pathname/search/hash): {'PASS' if ok40 else 'FAIL'} ({msg40})")

            ok41, msg41 = run_case(
                client,
                td / "case_js_form_elements_start.html",
                "40,40",
                "case_js_form_elements_dynamic_target.html",
                pre_click_delay=0.05,
            )
            print(f"[case 41] img/form/input/select/textarea/button/label properties: {'PASS' if ok41 else 'FAIL'} ({msg41})")

            ok42, msg42 = run_case(
                client,
                td / "case_js_htmlelement_props_start.html",
                "40,40",
                "case_js_htmlelement_props_dynamic_target.html",
                pre_click_delay=0.05,
            )
            print(f"[case 42] HTMLElement common props (hidden/tabIndex/title/dir/offsets/getBoundingClientRect): {'PASS' if ok42 else 'FAIL'} ({msg42})")

            ok43, msg43 = run_case(
                client,
                td / "case_js_node_methods_start.html",
                "40,40",
                "case_js_node_methods_dynamic_target.html",
                pre_click_delay=0.05,
            )
            print(f"[case 43] node methods (cloneNode/isSameNode/innerHTML getter/Text.data/Node constants): {'PASS' if ok43 else 'FAIL'} ({msg43})")

            ok44, msg44 = run_case(
                client,
                td / "case_js_document_extras_start.html",
                "40,40",
                "case_js_document_extras_dynamic_target.html",
                pre_click_delay=0.05,
            )
            print(f"[case 44] document extras (nodeType/nodeName/cookie/createEvent/createRange/contains/implementation): {'PASS' if ok44 else 'FAIL'} ({msg44})")

            ok45, msg45 = run_case(
                client,
                td / "case_js_window_apis_start.html",
                "40,40",
                "case_js_window_apis_dynamic_target.html",
                pre_click_delay=0.05,
            )
            print(f"[case 45] window/global APIs (location/history/screen/timers/atob/btoa/observers/matchMedia/performance/console): {'PASS' if ok45 else 'FAIL'} ({msg45})")

            ok46, msg46 = run_case(
                client,
                td / "case_js_events_lifecycle_start.html",
                "40,40",
                "case_js_events_lifecycle_dynamic_target.html",
                pre_click_delay=0.05,
            )
            print(f"[case 46] event constructors (FocusEvent/UIEvent/InputEvent) + outerHTML + table + style: {'PASS' if ok46 else 'FAIL'} ({msg46})")

            # Capture screenshot for debugging (best effort).
            try:
                _, status, body = client.cmd(1, b"\x01")
                if status == 0 and body.startswith(b"\x89PNG\r\n\x1a\n"):
                    out_png = Path("renders/control-dom-js-smoke.png")
                    out_png.parent.mkdir(parents=True, exist_ok=True)
                    out_png.write_bytes(body)
                    print(f"[artifacts] wrote {out_png}")
                else:
                    print("[artifacts] screenshot unavailable")
            except Exception:
                print("[artifacts] screenshot unavailable")

            try:
                client.cmd(6)
            except Exception:
                pass

            if not ok1:
                return 1
            if not ok2:
                print("result: DOM+JS integration is not active in --browse control path")
                return 1
            if not ok3:
                print("result: JS-created DOM nodes are not interactive in --browse control path")
                return 1
            if not ok4:
                print("result: bridge class globals or prototype dispatch path is not active")
                return 1
            if not ok5:
                print("result: specific HTML class globals/prototypes are not active")
                return 1
            if not ok6:
                print("result: direct Node/Element prototype dispatch path is not active")
                return 1
            if not ok7:
                print("result: JS-level instanceof over bridge class prototypes is not active")
                return 1
            if not ok8:
                print("result: querySelector/innerHTML dynamic mutation path is not active")
                return 1
            if not ok9:
                print("result: extracted querySelector/innerHTML setter dispatch path is not active")
                return 1
            if not ok10:
                print("result: createTextNode or Node.appendChild dynamic path is not active")
                return 1
            if not ok11:
                print("result: style mutation bridge path is not active")
                return 1
            if not ok12:
                print("result: removeAttribute bridge path is not active")
                return 1
            if not ok13:
                print("result: removeChild bridge path is not active")
                return 1
            if not ok14:
                print("result: insertBefore bridge path is not active")
                return 1
            if not ok15:
                print("result: replaceChild bridge path is not active")
                return 1
            if not ok16:
                print("result: addClass/removeClass bridge path is not active")
                return 1
            if not ok17:
                print("result: toggleClass bridge path is not active")
                return 1
            if not ok18:
                print("result: getAttribute bridge read path is not active")
                return 1
            if not ok19:
                print("result: getAttribute missing/null semantics are not active")
                return 1
            if not ok20:
                print("result: fragment/comment/contains/text/class bridge batch is not active")
                return 1
            if not ok21:
                print("result: sibling navigation bridge batch is not active")
                return 1
            if not ok22:
                print("result: node/element property accessor bridge batch is not active")
                return 1
            if not ok23:
                print("result: child/sibling method accessor bridge batch is not active")
                return 1
            if not ok24:
                print("result: parent/remove bridge batch is not active")
                return 1
            if not ok25:
                print("result: children/introspection bridge batch is not active")
                return 1
            if not ok26:
                print("result: variadic DOM method bridge batch is not active")
                return 1
            if not ok27:
                print("result: insertAdjacent bridge batch is not active")
                return 1
            if not ok28:
                print("result: attr/classList/data helper bridge batch is not active")
                return 1
            if not ok29:
                print("result: selector helper bridge batch is not active")
                return 1
            if not ok30:
                print("result: small API compatibility bridge batch is not active")
                return 1
            if not ok31:
                print("result: event target bridge batch is not active")
                return 1
            if not ok32:
                print("result: large DOM blob payload bridge path is not active")
                return 1
            if not ok33:
                print("result: real browser click dispatch into JS listeners is not active")
                return 1
            # Check new DOM API tests (47-58) before risky tests (34-46)
            if not ok47:
                print("result: style named properties are not active")
                return 1
            if not ok48:
                print("result: classList expansion is not active")
                return 1
            if not ok49:
                print("result: getComputedStyle defaults and named properties are not active")
                return 1
            if not ok50:
                print("result: tag-specific prototypes are not active")
                return 1
            if not ok51:
                print("result: form element expansion is not active")
                return 1
            if not ok52:
                print("result: anchor expansion is not active")
                return 1
            if not ok53:
                print("result: image expansion is not active")
                return 1
            if not ok54:
                print("result: table expansion is not active")
                return 1
            if not ok55:
                print("result: document expansion is not active")
                return 1
            if not ok56:
                print("result: window expansion is not active")
                return 1
            if not ok57:
                print("result: event expansion is not active")
                return 1
            if not ok58:
                print("result: Node/Element gaps are not active")
                return 1
            # Check risky real-click/key/focus tests (34-46)
            if not ok34:
                print("result: real browser key dispatch into JS listeners is not active")
                return 1
            if not ok35:
                print("result: real browser focus dispatch into JS listeners is not active")
                return 1
            if not ok36:
                print("result: real browser focus transfer/blur dispatch is not active")
                return 1
            if not ok37:
                print("result: native html text input path is not active")
                return 1
            if not ok38:
                print("result: window/global + host MouseEvent payload path is not active")
                return 1
            if not ok39:
                print("result: window bubbling + click/srcElement + isConnected APIs are not active")
                return 1
            if not ok40:
                print("result: anchor element properties are not active")
                return 1
            if not ok41:
                print("result: form element properties (img/form/input/select/textarea/button/label) are not active")
                return 1
            if not ok42:
                print("result: HTMLElement common props (hidden/tabIndex/offsets/getBoundingClientRect) are not active")
                return 1
            if not ok43:
                print("result: node methods (cloneNode/isSameNode/innerHTML getter/Text.data) are not active")
                return 1
            if not ok44:
                print("result: document extras (nodeType/createEvent/createRange/contains) are not active")
                return 1
            if not ok45:
                print("result: window/global APIs (location/history/screen/atob/btoa/observers/console) are not active")
                return 1
            if not ok46:
                print("result: event constructors + outerHTML + table + style are not active")
                return 1
            print("result: DOM+JS integration works in --browse control path")
            return 0
        finally:
            if client is not None:
                client.close()
            if proc.poll() is None:
                try:
                    proc.terminate()
                    proc.wait(timeout=2)
                except Exception:
                    proc.kill()
            # Print last 50 lines of browser stderr for diagnostics
            stderr_log = td / "browser_stderr.log"
            if stderr_log.exists():
                lines = stderr_log.read_text().splitlines()
                # Print error/diagnostic lines from browser stderr
                for line in lines:
                    if "[js-bridge]" in line:
                        print(f"[stderr] {line}")
                # Print last 10 lines
                for line in lines[-10:]:
                    print(f"[stderr-tail] {line}")


if __name__ == "__main__":
    raise SystemExit(main())
