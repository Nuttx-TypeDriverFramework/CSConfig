"""End-to-end checks for editable inputs, a computed value, and its visibility."""
from pathlib import Path
from tempfile import TemporaryDirectory
import json
import subprocess

project = Path(__file__).resolve().parents[3] / "Cli" / "CSConfig.Cli.csproj"
with TemporaryDirectory() as directory:
    scratch = Path(directory)
    artifacts = scratch / "artifacts"
    subprocess.run(["dotnet", "build", str(project), "--artifacts-path", str(artifacts), "--nologo", "-v:q"], check=True)
    runner = artifacts / "bin" / "CSConfig.Cli" / "debug" / "CSConfig.Cli.dll"
    help_run = subprocess.run(["dotnet", str(runner), "--help"], capture_output=True, text=True, check=True)
    assert "export-standalone" in help_run.stdout and "decode-dtb" in help_run.stdout

    header = scratch / "config.h"
    selections = scratch / "input.json"
    def export(inputs, *, check=True):
        selections.write_text(json.dumps(inputs), encoding="utf-8")
        return subprocess.run(["dotnet", str(runner), "export-standalone",
                               "--source", "authoring-example",
                               "--output", str(header),
                               "--edits", str(selections)], check=check)

    export({})
    lines = header.read_text(encoding="utf-8").splitlines()
    assert "#define SUM_RESULT 5" in lines and "#define SUM_ACTIVE_DETAIL 1" in lines
    assert not any("SUM_IDLE_DETAIL" in line for line in lines)
    export({"SUM_FIRST": "4"})
    lines = header.read_text(encoding="utf-8").splitlines()
    assert "#define SUM_SECOND 5" in lines and "#define SUM_RESULT 9" in lines
    export({"SUM_FIRST": "4", "SUM_SECOND": "8"})
    assert "#define SUM_RESULT 12" in header.read_text(encoding="utf-8").splitlines()
    export({"SUM_FIRST": "7", "SUM_SECOND": "8"})
    assert "#define SUM_RESULT 15" in header.read_text(encoding="utf-8").splitlines()
    export({"SUM_SUBTRACT": "y", "SUM_FIRST": "7", "SUM_SECOND": "8"})
    assert "#define SUM_RESULT -1" in header.read_text(encoding="utf-8").splitlines()
    previous = header.read_bytes()
    assert export({"SUM_FIRST": "-1"}, check=False).returncode == 1
    assert header.read_bytes() == previous
    export({"SUM_FIRST": "-1", "SUM_ENABLED": "n"})
    previous = header.read_bytes()
    assert b"SUM_RESULT" not in previous and b"SUM_ACTIVE_DETAIL" not in previous
    assert b"#define SUM_IDLE_DETAIL 1" in previous
    assert export({"SUM_RESULT": "9"}, check=False).returncode == 1
    assert header.read_bytes() == previous
