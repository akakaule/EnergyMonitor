#!/usr/bin/python3 -I
"""Enters one property's own Shelly key in deploy/local/.env, and restarts only this app if asked to.

  set-shelly-key.py hjem          type the key at a hidden prompt
  set-shelly-key.py hjem --undo   put back what was there before (also when that was no key)

Over ssh: ssh -t <machine> <path>/set-shelly-key.py hjem

The key is never printed. Shelly__AuthKey, the key of every property without one of its own, is not touched.
"""
import getpass
import json
import os
import re
import stat
import subprocess
import sys
import tempfile
import time
import urllib.request
import warnings

APP_DIR = os.path.join(os.path.dirname(os.path.dirname(os.path.realpath(__file__))), "deploy", "local")
ENV_FILE = os.path.join(APP_DIR, ".env")
STATE_DIR = os.path.expanduser("~/.config/energymonitor")


class Stop(Exception):
    """Ends the script with a text that is safe to print."""


def hidden(prompt):
    """Asks without showing what is typed; stops where the terminal cannot hide it, instead of showing it."""
    with warnings.catch_warnings():
        warnings.simplefilter("error", getpass.GetPassWarning)
        try:
            return "".join(getpass.getpass(prompt).split())
        except getpass.GetPassWarning:
            raise Stop("This terminal cannot hide the key, so it was not asked for. Nothing was sent or changed.") from None


def read(path):
    with open(path, encoding="utf-8", newline="") as file:
        return file.read()


def line_of(text, name):
    """The value of the setting; None when the file does not have it."""
    lines = re.findall(rf"^{re.escape(name)}=(.*)$", text, re.M)
    if len(lines) > 1:
        raise Stop(f"There is more than one {name} line in .env. Nothing was changed.")
    return lines[0].rstrip("\r") if lines else None


def with_line(text, name, value):
    """The text with only this setting changed: added at the end when new, removed when the value is None."""
    if value is None:
        return re.sub(rf"^{re.escape(name)}=.*\n?", "", text, flags=re.M)
    if line_of(text, name) is not None:
        return re.sub(rf"^{re.escape(name)}=[^\r\n]*", lambda _: f"{name}={value}", text, flags=re.M)
    return text + ("" if not text or text.endswith("\n") else "\n") + f"{name}={value}\n"


def write(path, text, mode):
    """Writes the whole file beside the old one and swaps it in, so it is never half written."""
    handle, temporary = tempfile.mkstemp(dir=os.path.dirname(path), prefix=".env.")
    try:
        with os.fdopen(handle, "w", encoding="utf-8", newline="") as file:
            os.fchmod(file.fileno(), mode)
            file.write(text)
            file.flush()
            os.fsync(file.fileno())
        os.replace(temporary, path)
    except BaseException:
        if os.path.exists(temporary):
            os.unlink(temporary)
        raise


def replace(new, kept):
    path = os.path.realpath(ENV_FILE)
    text = read(path)
    old = {name: line_of(text, name) for name in new}
    if old == new:
        raise Stop("That is what .env already has. Nothing was changed.")
    changed = text
    for name, value in new.items():
        changed = with_line(changed, name, value)
    os.makedirs(STATE_DIR, mode=0o700, exist_ok=True)
    write(kept, json.dumps(old), 0o600)
    write(path, changed, stat.S_IMODE(os.stat(path).st_mode))


def ask_for(key_name, server_name):
    text = read(ENV_FILE)
    shared = line_of(text, "Shelly__ServerUri") or ""
    key = hidden("This house's Shelly key (hidden while you paste, then Enter): ")
    if not re.fullmatch(r"[A-Za-z0-9+/=_.-]{16,}", key):
        raise Stop("That does not look like a whole Shelly key. Nothing was changed.")
    if key == line_of(text, "Shelly__AuthKey"):
        raise Stop("That is the shared key, which .env already has. Nothing was changed.")
    present = line_of(text, server_name) or shared
    server = input(f"Server shown next to the key (Enter = {present}): ").strip().lower() or present
    if not re.fullmatch(r"(https://)?[a-z0-9-]+(\.[a-z0-9-]+)*\.shelly\.cloud(:\d+)?/?", server):
        raise Stop("That is not a Shelly server (it must end in .shelly.cloud). Nothing was changed.")
    return {key_name: key, server_name: None if server == shared else server}


def restart():
    into = time.time() % 900
    wait = 900 - into + 90 if into > 840 else 90 - into if into < 90 else 0
    if wait:
        print(f"Waiting {int(wait) + 1} seconds for EnergyMonitor's own reading to finish ...", flush=True)
        time.sleep(wait)
    command = ["docker", "compose", "up", "-d", "--no-build", "--no-deps", "energymonitor"]
    if subprocess.run(command, cwd=APP_DIR, check=False).returncode != 0:
        raise Stop("The restart failed; the lines above say why. The setting is saved.")
    for _ in range(30):
        time.sleep(1)
        try:
            with urllib.request.urlopen("http://127.0.0.1:8080/", timeout=3) as response:
                if response.status == 200:
                    print("\n  EnergyMonitor is running with the new setting. It reads the thermometers at the next quarter hour.")
                    return
        except OSError:
            continue
    raise Stop("EnergyMonitor did not answer within 30 seconds. The setting is saved; to go back: add --undo")


def main():
    arguments = sys.argv[1:]
    undo = "--undo" in arguments
    names = [a for a in arguments if a != "--undo"]
    if len(names) != 1 or not re.fullmatch(r"[a-z0-9][a-z0-9-]{0,40}", names[0]):
        raise Stop("Use: set-shelly-key.py hjem, or set-shelly-key.py hjem --undo. Never put the key on the command line.")
    if not (sys.stdin.isatty() and sys.stdout.isatty()):
        raise Stop("There is no terminal to hide the key in. Over ssh, use: ssh -t")
    house = names[0]
    kept = os.path.join(STATE_DIR, f"shelly-key-{house}.previous")
    if undo:
        if not os.path.exists(kept):
            raise Stop("There is nothing kept to go back to. Nothing was changed.")
        replace(json.loads(read(kept)), kept)
        print(f"\n  What .env had before for {house} is back.")
    else:
        prefix = f"Shelly__Properties__{house}__"
        replace(ask_for(prefix + "AuthKey", prefix + "ServerUri"), kept)
        print(f"\n  The key for {house} is saved. The shared key is unchanged. To go back: add --undo")
    if input("Restart EnergyMonitor now, so that it uses it? It is away for a few seconds. [y/N]: ").strip().lower() in ("y", "yes", "j", "ja"):
        restart()
    else:
        print("  Not restarted: EnergyMonitor uses the old setting until it is.")


if __name__ == "__main__":
    try:
        main()
    except Stop as reason:
        print(f"\n  {reason}")
        sys.exit(1)
    except (KeyboardInterrupt, EOFError):
        print("\n  Stopped.")
        sys.exit(1)
    except Exception as error:  # a traceback could show a key
        print(f"\n  Failed ({type(error).__name__}).")
        sys.exit(1)
