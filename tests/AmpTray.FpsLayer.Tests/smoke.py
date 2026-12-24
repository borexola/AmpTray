#!/usr/bin/env python3
"""Real rendering test. Run under an isolated X server, never on a user's desktop.

Usage: xvfb-run -a python3 tests/AmpTray.FpsLayer.Tests/smoke.py path/to/libamptray_fps.so
Pass 'wayland' as a second argument inside an isolated Wayland session.
Requires vulkan-tools and Mesa's software Vulkan ICD. Does not install/register anything globally.
"""
import json
import os
from pathlib import Path
import socket
import subprocess
import sys
import tempfile
import time

library = Path(sys.argv[1]).resolve(strict=True)
wsi = sys.argv[2] if len(sys.argv) > 2 else "xcb"
icds = list(Path("/usr/share/vulkan/icd.d").glob("*lvp*.json"))
assert icds, "Mesa's software Vulkan ICD is required"
with tempfile.TemporaryDirectory(prefix="amptray-fps-") as temporary:
    root = Path(temporary)
    config = root / "vulkan/implicit_layer.d"
    config.mkdir(parents=True)
    manifest = config / "amptray_fps.json"
    manifest.write_text(json.dumps({
        "file_format_version": "1.2.0",
        "layer": {
            "name": "VK_LAYER_AMPTRAY_fps", "type": "GLOBAL",
            "library_path": str(library), "library_arch": "64",
            "api_version": "1.3.0", "implementation_version": "1",
            "description": "AmpTray presentation counter",
            "disable_environment": {"AMPTRAY_FPS_DISABLE": "1"}
        }
    }))
    env = os.environ.copy()
    if wsi == "wayland":
        display = env.get("WAYLAND_DISPLAY", "wayland-0")
        if not os.path.isabs(display):
            display = str(Path(env["XDG_RUNTIME_DIR"]) / display)
        env["WAYLAND_DISPLAY"] = display
    env.update(XDG_CONFIG_HOME=str(root), XDG_RUNTIME_DIR=str(root),
               XDG_DATA_HOME=str(root), VK_DRIVER_FILES=str(icds[0]))
    for name in ("VK_INSTANCE_LAYERS", "VK_LAYER_PATH", "VK_IMPLICIT_LAYER_PATH",
                 "VK_ADD_IMPLICIT_LAYER_PATH", "AMPTRAY_FPS_DISABLE"):
        env.pop(name, None)
    command = ["vkcube", "--present_mode", "1"]
    if wsi != "xcb":
        command += ["--wsi", wsi]

    def stop(process):
        if process.poll() is None:
            process.terminate()
        try:
            process.wait(3)
        except subprocess.TimeoutExpired:
            process.kill()
            process.wait(3)

    endpoint = str(root / "amptray-fps.sock")
    with socket.socket(socket.AF_UNIX, socket.SOCK_DGRAM) as receiver:
        receiver.bind(endpoint)
        receiver.settimeout(15)
        with tempfile.TemporaryFile() as log:
            game = subprocess.Popen(command, env=env, stdout=log, stderr=log)
            try:
                rates = []
                for _ in range(5):
                    fields = receiver.recv(256).decode("ascii").split()
                    assert len(fields) == 6 and fields[0] == "ATFPS1", fields
                    assert int(fields[1]) == game.pid, fields
                    rate = int(fields[4]) * 1e9 / int(fields[5])
                    assert 0 < rate < 100000, fields
                    rates.append(round(rate, 1))
                assert game.poll() is None
                print(wsi, "automatic presentation samples:", rates)
            except Exception:
                log.seek(0)
                print(log.read().decode(errors="replace"), file=sys.stderr)
                raise
            finally:
                stop(game)

        receiver.setblocking(False)
        try:
            while True:
                receiver.recv(256)
        except BlockingIOError:
            pass
        env["AMPTRAY_FPS_DISABLE"] = "1"
        game = subprocess.Popen(command + ["--c", "120"], env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        try:
            assert game.wait(15) == 0, "disabled layer prevented rendering/clean shutdown"
            try:
                receiver.recv(256)
                raise AssertionError("disabled layer sent data")
            except BlockingIOError:
                pass
        finally:
            stop(game)
    # Missing receiver must not block presentation, even after the socket was removed.
    os.unlink(endpoint)
    env.pop("AMPTRAY_FPS_DISABLE")
    game = subprocess.Popen(command + ["--c", "120"], env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    try:
        assert game.wait(15) == 0, "missing receiver prevented rendering/clean shutdown"
    finally:
        stop(game)
    print("PASS: automatic discovery, samples, disable override, receiver absent")
