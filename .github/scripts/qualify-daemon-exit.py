"""Qualify the built daemon as a real child process, not merely its ExecuteTask."""
import json
from pathlib import Path
import platform
import subprocess
import tempfile


def main():
    dll = (Path(__file__).resolve().parents[2] /
           "src/DeltaZulu.Agent.Daemon/bin/Release/net10.0/dzagentd.dll")
    assert dll.is_file(), f"Missing built daemon: {dll}"
    with tempfile.TemporaryDirectory(prefix="dz-daemon-exit-") as directory:
        root = Path(directory)
        profiles = root / "profiles"
        profiles.mkdir()
        config = root / "dzagent.yaml"
        config.write_text(f"""id: test-agent
profilesPath: {json.dumps(str(profiles))}
pipeline:
  input:
    mode: profiles
  filter:
    mode: profiles
  output:
    mode: console
buffer:
  path: ./buffer
forwarder:
  endpoints:
    - host: 127.0.0.1
      port: 6514
""", encoding="utf-8")
        resource_platform = {"Windows": "windows", "Linux": "linux"}.get(platform.system(), "portable")
        (profiles / "invalid.yaml").write_text(f"""id: invalid-admission
name: Invalid production query
mandatory: true
resource:
  platform: {resource_platform}
  family: syslog
filter:
  query: EventLog | limit 1
""", encoding="utf-8")
        cases = [
            ("mandatory admission", config, "KqlQueryExecutionException"),
            ("missing configuration", root / "missing.yaml", "FileNotFoundException"),
        ]
        for label, path, diagnostic in cases:
            result = subprocess.run(
                ["dotnet", str(dll), "--config", str(path)],
                cwd=root, capture_output=True, text=True, errors="replace", timeout=30,
                check=False,
            )
            print(f"{label}: process exit code {result.returncode}", flush=True)
            print(result.stdout, flush=True)
            print(result.stderr, flush=True)
            assert result.returncode == 1, f"{label}: expected exit 1, got {result.returncode}"
            assert diagnostic in result.stdout + result.stderr, f"{label}: missing {diagnostic}"


if __name__ == "__main__":
    main()
