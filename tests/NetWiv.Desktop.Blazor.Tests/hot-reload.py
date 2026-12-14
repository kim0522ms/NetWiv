"""Exercise a real development window. Run from a desktop test session with Python 3.10+."""

import os
from pathlib import Path
import queue
import shutil
import signal
import subprocess
import sys
import tempfile
import threading
import time

ROOT = Path(__file__).resolve().parents[2]
TOOLCHAIN = ROOT / "src/NetWiv.Toolchain"
CLI = ["dotnet", TOOLCHAIN / "bin/Debug/net8.0/NetWiv.Toolchain.dll"]

# Read the rendered DOM through the host, including the actual input binding and computed styles.
PROBE = r'''
var instance = Guid.NewGuid().ToString("N");
CancellationToken? original = null;
string previous = "";
while (!window.IsClosed)
{
    await Task.Delay(150);
    try
    {
        var state = await window.WebView.EvaluateScriptAsync("""
            (() => {
              const get = s => document.querySelector(s);
              if (!get('button') || !get('input')) return '';
              if (document.title === 'initial' && !window.clicked) {
                window.clicked = true;
                get('input').value = 'saved';
                get('input').dispatchEvent(new Event('change', {bubbles:true}));
                get('button').click();
              }
              return [document.title, get('h1').textContent, get('button').textContent,
                get('input').value, get('span').textContent, getComputedStyle(document.body).paddingTop,
                getComputedStyle(get('main')).paddingBottom].join('|');
            })()
            """);
        if (state.GetString() is { Length: > 0 } value && previous != value)
        {
            previous = value;
            original ??= window.WebView.DocumentLifetime;
            string document = original == window.WebView.DocumentLifetime ? "same" : "new";
            Console.WriteLine($"DOM {instance} {document} {value}");
        }
    }
    catch (Exception e) when (e is InvalidOperationException or OperationCanceledException) { }
}
'''


def replace(path, old, new):
    source = path.read_text(encoding="utf-8")
    if old not in source:
        raise AssertionError(f"Missing starter input in {path.name}")
    path.write_text(source.replace(old, new), encoding="utf-8")


def exercise(app, framework):
    subprocess.run([*CLI, "init", app, "--framework-source", ROOT, "--framework", framework, "--blazor"], check=True)
    page = app / "wwwroot/index.html"
    css = app / "wwwroot/app.css"
    scoped = app / "Counter.razor.css"
    razor = app / "Counter.razor"
    code = app / "State.cs"
    replace(page, "<title>NetWiv Blazor</title>", '<title>initial</title><link rel="stylesheet" href="/app.css">')
    css.write_text("body { padding-top: 11px; }", encoding="utf-8")
    replace(scoped, "main {", "main { padding-bottom: 17px;")
    replace(razor, "NetWiv Blazor</h1>", 'before @State.Text()</h1>\n  <input @bind="name" /><span>@name</span>')
    replace(razor, "private int count;", 'private int count;\n    private string name = "";')
    code.write_text('namespace Starter; static class State { public static string Text() => "one"; }', encoding="utf-8")
    replace(app / "Program.cs", "await host.CreateWindowAsync", "var window = await host.CreateWindowAsync")
    replace(app / "Program.cs", "}, options);", "}, options);\n" + PROBE)
    lines = queue.Queue()
    command = [*CLI, "dev", "--directory", app]
    with subprocess.Popen(command, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, errors="replace",
                          start_new_session=os.name != "nt",
                          creationflags=subprocess.CREATE_NEW_PROCESS_GROUP if os.name == "nt" else 0) as dev:
        def read():
            for line in dev.stdout:
                if line.startswith("[dev]"):
                    print(line.rstrip(), flush=True)
                lines.put(line.rstrip())
            lines.put(None)

        def wait(*expected, timeout=30):
            deadline = time.monotonic() + timeout
            while True:
                try:
                    line = lines.get(timeout=max(0, deadline - time.monotonic()))
                except queue.Empty:
                    raise TimeoutError(f"Waiting for {expected}") from None
                if line is None:
                    raise RuntimeError("Development host exited early")
                if any(value in line for value in expected):
                    return line

        threading.Thread(target=read, daemon=True).start()
        try:
            saved = "|Count: 1|saved|saved|"
            initial = wait("same initial|before one" + saved + "11px|17px", timeout=120)
            instance = initial.split("same initial|")[0]
            unchanged = instance + "same initial|"
            # The first render can precede dotnet watch's source baseline. Reissue
            # a distinct rendered value so a missed baseline cannot turn the next
            # attempt into a no-op. Only the original DOM may acknowledge it.
            heading = "before"
            deadline = time.monotonic() + 90
            attempt = 0
            while True:
                attempt += 1
                previous, heading = heading, f"after{attempt}"
                replace(razor, previous + " @State", heading + " @State")
                try:
                    wait(unchanged + heading + " one" + saved + "11px|17px", timeout=min(5, deadline - time.monotonic()))
                    break
                except TimeoutError:
                    if time.monotonic() >= deadline:
                        raise
            replace(code, '"one"', '"two"')
            wait(unchanged + heading + " two" + saved + "11px|17px")
            replace(css, "11px", "12px")
            wait(unchanged + heading + " two" + saved + "12px|17px")
            replace(scoped, "17px", "19px")
            wait(unchanged + heading + " two" + saved + "12px|19px")
            replace(razor, heading + " @State", "after @!oops! @State")
            # SDK 8 can report the generated C# diagnostic instead of Razor's.
            wait("RZ1005", "CS1525")
            replace(razor, "after @!oops! @State", "fixed @State")
            wait(unchanged + "fixed two" + saved + "12px|19px")
            # A new static asset must not terminate the SDK's Hot Reload workspace.
            (app / "wwwroot/new.css").write_text("body { margin: 1px; }", encoding="utf-8")
            wait("Stylesheet update dispatched")
            replace(page, "<title>initial", "<title>reloaded")
            wait(instance + "new reloaded|fixed two|Count: 0|||12px|19px")
            # A changed scope set needs new Razor-generated attributes and a fresh process.
            scoped.unlink()
            removed = wait("same reloaded|fixed two|Count: 0|||12px|0px", timeout=90)
            if removed.startswith(instance):
                raise AssertionError("Removing the CSS scope did not restart the host.")
            scoped.write_text("main { padding-bottom: 23px; }", encoding="utf-8")
            added = wait("same reloaded|fixed two|Count: 0|||12px|23px", timeout=90)
            if added.startswith(removed.split("same reloaded")[0]):
                raise AssertionError("Adding a CSS scope did not restart the host.")
        finally:
            if dev.poll() is None:
                dev.send_signal(signal.CTRL_BREAK_EVENT if os.name == "nt" else signal.SIGINT)
                dev.wait(timeout=15)


if __name__ == "__main__":
    subprocess.run(["dotnet", "build", TOOLCHAIN, "-c", "Debug"], cwd=ROOT, check=True)
    temporary = Path(tempfile.mkdtemp()).resolve()
    try:
        exercise(temporary, sys.argv[1] if len(sys.argv) > 1 else "net10.0")
    finally:
        # On Windows the final app may release its assembly shortly after watch exits.
        deadline = time.monotonic() + 3
        while True:
            try:
                shutil.rmtree(temporary)
                break
            except PermissionError:
                if time.monotonic() >= deadline:
                    raise
                time.sleep(0.1)
    print("PASS Blazor counter and input across Razor, C#, CSS, isolated CSS and error recovery, then HTML reload")
