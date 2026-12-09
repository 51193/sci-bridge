#!/usr/bin/env python3
"""Feature tests for copy/extract/symlink/jobs.

Run after building SciBridge.TestHost:
    .venv/bin/python tests/features.py
"""
import gzip
import json
import os
import pathlib
import shutil
import subprocess
import sys
import tarfile
import time
import zipfile

HERE = pathlib.Path(__file__).resolve().parent
ROOT = HERE.parent
WORK = ROOT / ".testtmp" / "features"
TESTHOST_DLL = ROOT / "src/SciBridge.TestHost/bin/Release/net10.0/SciBridge.TestHost.dll"

sys.path.insert(0, str(HERE))
from sftp_server import create_listener  # noqa: E402
from bridge_client import (  # noqa: E402
    Bridge, create_job, job, json_call, read_all, request, text_call, upload,
    wait_job, USER, PASSWORD,
)

PASSED, FAILED = [], []


def check(name, ok, detail=""):
    (PASSED if ok else FAILED).append(name)
    print(("  PASS  " if ok else "  FAIL  ") + name)
    if not ok and detail:
        for line in str(detail).splitlines()[:10]:
            print("        " + line)


def build_fixture(base):
    base = pathlib.Path(base)
    root = base / "root"
    root.mkdir(parents=True)
    (root / "a.txt").write_text("hello\n", encoding="utf-8")
    os.chmod(root / "a.txt", 0o640)
    os.utime(root / "a.txt", (1600000000, 1600000000))
    (root / "dir").mkdir()
    (root / "dir" / "b.txt").write_text("bee\n", encoding="utf-8")
    (root / "dir" / "sub").mkdir()
    (root / "dir" / "sub" / "c.txt").write_text("sea\n", encoding="utf-8")
    (root / "same.txt").write_text("existing\n", encoding="utf-8")
    with open(root / "cancel.bin", "wb") as f:
        f.truncate(300 * 1024 * 1024)
    (root / "outside").mkdir()
    (base / "outside-secret.txt").write_text("SECRET", encoding="utf-8")
    os.symlink(str(base / "outside-secret.txt"), str(root / "link_out"))

    with zipfile.ZipFile(root / "sample.zip", "w") as z:
        z.writestr("top.txt", "top\n")
        z.writestr("nested/x.txt", "x\n")
    with zipfile.ZipFile(root / "slip.zip", "w") as z:
        z.writestr("../escaped.txt", "escape\n")
    with zipfile.ZipFile(root / "duplicate.zip", "w") as z:
        z.writestr("dup.txt", "one")
        z.writestr("dup.txt", "two")
    with zipfile.ZipFile(root / "link.zip", "w") as z:
        link = zipfile.ZipInfo("symlink.txt")
        link.create_system = 3
        link.external_attr = (0o120777 << 16)
        z.writestr(link, "../outside-secret.txt")
    with tarfile.open(root / "sample.tar.gz", "w:gz") as t:
        t.add(root / "a.txt", arcname="a.txt")
        t.add(root / "dir", arcname="dir")
    with gzip.open(root / "single.txt.gz", "wb") as g:
        g.write(b"gzip content\n")
    subprocess.run(["7z", "a", "-bd", "-y", "sample.7z", "a.txt", "dir"],
                   cwd=root, check=True, stdout=subprocess.DEVNULL)
    many = root / "many"
    many.mkdir()
    for i in range(1000):
        (many / f"f{i:04d}.dat").write_bytes(b"x" * 1024)
    os.symlink(str(root / "dir"), str(root / "dir_link"))


def main():
    if not TESTHOST_DLL.exists():
        print("TestHost not built")
        return 2
    if WORK.exists():
        try:
            shutil.rmtree(WORK)
        except FileNotFoundError:
            pass
        except PermissionError:
            subprocess.run(["chmod", "-R", "u+rwX", str(WORK)], check=False)
            try:
                shutil.rmtree(WORK)
            except FileNotFoundError:
                pass
    WORK.mkdir(parents=True)
    root = WORK / "root"
    build_fixture(WORK)
    rar_fixture = os.environ.get("SCIBRIDGE_RAR_FIXTURE")
    if rar_fixture and pathlib.Path(rar_fixture).is_file():
        shutil.copy2(rar_fixture, root / "sample.rar")
    appdata = WORK / "appdata"
    port, _fp, stop = create_listener(str(root), USER, PASSWORD, allow_write=True, log_path=str(WORK / "ops.jsonl"))

    writer = None
    reader = None
    try:
        print(f"\n=== SciBridge feature tests (ssh server on {port}) ===\n")
        writer = Bridge(port, WORK / "known_writer.json", allow_copy_file=True,
                        allow_copy_dir=True, allow_extract=True, allow_symlink=True,
                        data_home=appdata)
        check("feature bridge starts", writer.ready, writer.startup_error)
        if not writer.ready:
            return 1
        status, health, _ = json_call(writer, "health")
        check("health reports all write permissions",
              status == 200 and health["allowCopyFile"] and health["allowCopyDirectory"]
              and health["allowExtract"] and health["allowSymlink"], health)
        check("handoff documents jobs and cleanup",
              "copy-file" in writer.handoff and "copy-dir" in writer.handoff
              and "extract" in writer.handoff and "/cleanup" in writer.handoff,
              writer.handoff[:1000])
        check("handoff documents job list, failure fields and limits",
              "/jobs?format=json" in writer.handoff and "errorCategory" in writer.handoff
              and "staging" in writer.handoff and "50 GiB" in writer.handoff
              and "50,000" in writer.handoff, writer.handoff[:1500])

        # ---------------------------------------------------------- copy file
        status, source_stat, _ = json_call(writer, "stat", path="a.txt")
        dto = create_job(writer, "copy-file", **{"from": "a.txt", "to": "a-copy.txt"})
        dto = wait_job(writer, dto["jobId"])
        check("copy-file completes", dto["state"] == "completed", dto)
        status, text, _ = text_call(writer, "read", path="a-copy.txt")
        check("copy-file preserves content", status == 200 and text == "hello\n", text)
        curl = subprocess.run(
            ["curl", "-sS", "--noproxy", "*", "--fail-with-body", "-G", "-X", "POST",
             "--data-urlencode", "from=a.txt", "--data-urlencode", "to=curl-copy.txt",
             f"{writer.base_url}copy-file"],
            capture_output=True, text=True, timeout=30)
        try:
            curl_dto = json.loads(curl.stdout) if curl.returncode == 0 else {}
        except Exception:
            curl_dto = {}
        check("handoff curl pattern encodes a POST query",
              curl.returncode == 0 and curl_dto.get("state") in ("queued", "running", "completed"),
              curl.stderr[:300] or curl.stdout[:300])
        if curl_dto.get("jobId"):
            wait_job(writer, curl_dto["jobId"], timeout=60)
        status, dest_stat, _ = json_call(writer, "stat", path="a-copy.txt")
        check("copy-file preserves mode and mtime",
              status == 200 and source_stat["entry"]["mode"] == dest_stat["entry"]["mode"]
              and source_stat["entry"]["mtime"] == dest_stat["entry"]["mtime"],
              f"{source_stat} {dest_stat}")
        dto = create_job(writer, "copy-file", **{"from": "a.txt", "to": "same.txt"})
        dto = wait_job(writer, dto["jobId"])
        check("copy-file refuses to overwrite", dto["state"] == "failed" and "已存在" in dto["error"], dto)
        dto = create_job(writer, "copy-file", **{"from": "link_out", "to": "link-copy.txt"})
        dto = wait_job(writer, dto["jobId"])
        check("copy-file refuses a symlink source", dto["state"] == "failed", dto)

        dto = create_job(writer, "copy-file", **{"from": "cancel.bin", "to": "cancel-copy.bin"})
        time.sleep(1)
        status, body, _ = request(writer, f"job/{dto['jobId']}/cancel", method="POST")
        check("job cancel accepts a running job", status == 202, body[:200])
        dto = wait_job(writer, dto["jobId"], timeout=60)
        check("job cancel reaches cancelled state",
              dto["state"] == "cancelled" and not (root / "cancel-copy.bin").exists(), dto)
        status, cleaned, _ = request(writer, f"job/{dto['jobId']}/cleanup", method="POST")
        check("cancelled copy-file staging can be cleaned", status == 200, cleaned[:200])

        # ----------------------------------------------------------- copy dir
        dto = create_job(writer, "copy-dir", **{"from": "dir", "to": "dir-copy"})
        dto = wait_job(writer, dto["jobId"])
        check("copy-dir completes", dto["state"] == "completed" and dto["files"] == 3, dto)
        status, listing, _ = json_call(writer, "list", path="dir-copy")
        check("copy-dir copies nested entries", status == 200 and listing["count"] == 2, listing)
        status, text, _ = text_call(writer, "read", path="dir-copy/sub/c.txt")
        check("copy-dir preserves nested content", text == "sea\n", text)
        dto = create_job(writer, "copy-dir", **{"from": "dir", "to": "dir-copy"})
        dto = wait_job(writer, dto["jobId"])
        check("copy-dir refuses to overwrite", dto["state"] == "failed", dto)
        status, clean, _ = request(writer, f"job/{dto['jobId']}/cleanup", method="POST", format="json")
        check("cleanup of a job that never created staging is a no-op",
              status == 200, f"{status} {clean[:200]}")
        dto = create_job(writer, "copy-dir", **{"from": "dir", "to": "dir/inside"})
        dto = wait_job(writer, dto["jobId"])
        check("copy-dir refuses target inside source",
              dto["state"] == "failed" and "内部" in dto["error"], dto)
        dto = create_job(writer, "copy-dir", **{"from": "dir_link", "to": "dir-link-copy"})
        dto = wait_job(writer, dto["jobId"])
        check("copy-dir refuses a symlink source", dto["state"] == "failed", dto)
        dto = create_job(writer, "copy-dir", **{"from": "many", "to": "many-copy"})
        dto = wait_job(writer, dto["jobId"], timeout=300)
        check("copy-dir handles 1000 files", dto["state"] == "completed" and dto["files"] == 1000, dto)

        # ------------------------------------------------------------ symlink
        status, body, _ = request(writer, "symlink", method="POST", path="shortcut", target="a.txt")
        check("symlink creates a link", status == 200, body[:300])
        status, st, _ = json_call(writer, "stat", path="shortcut")
        check("symlink is reported as a link", status == 200 and st["entry"]["type"] == "link", st)
        status, text, _ = text_call(writer, "read", path="shortcut")
        check("read still refuses to follow a newly created symlink", status == 400, text[:200])
        status, body, _ = request(writer, "symlink", method="POST",
                                  path="shortcut-abs", target="/etc/passwd")
        check("symlink rejects an absolute target", status == 400, body[:200])
        status, body, _ = request(writer, "symlink", method="POST",
                                  path="shortcut-escape", target="link_out/secret")
        check("symlink rejects a target through an outside link", status == 400, body[:200])
        status, body, _ = request(writer, "symlink", method="POST",
                                  path="shortcut", target="a.txt")
        check("symlink refuses an existing link path", status == 400, body[:200])

        # ------------------------------------------------------------ extract
        dto = create_job(writer, "extract", path="sample.zip", dest="unzip-seed")
        dto = wait_job(writer, dto["jobId"])
        check("extract creates a destination", dto["state"] == "completed", dto)
        dto = create_job(writer, "extract", path="sample.zip", dest="unzip-seed")
        dto = wait_job(writer, dto["jobId"])
        check("extract refuses an existing destination", dto["state"] == "failed", dto)
        status, clean, _ = request(writer, f"job/{dto['jobId']}/cleanup", method="POST")
        check("cleanup after destination-exists failure is safe", status == 200, clean[:200])

        for archive, dest, expected in [
            ("sample.zip", "unzip", "nested/x.txt"),
            ("sample.tar.gz", "untar", "dir/sub/c.txt"),
            ("single.txt.gz", "ungz", "single.txt"),
            ("sample.7z", "un7z", "dir/sub/c.txt"),
        ]:
            dto = create_job(writer, "extract", path=archive, dest=dest)
            dto = wait_job(writer, dto["jobId"], timeout=300)
            check(f"extract {archive} completes", dto["state"] == "completed", dto)
            status, text, _ = text_call(writer, "read", path=f"{dest}/{expected}")
            check(f"extract {archive} has expected content", status == 200, text[:200])

        if rar_fixture and pathlib.Path(rar_fixture).is_file():
            dto = create_job(writer, "extract", path="sample.rar", dest="rar-out")
            dto = wait_job(writer, dto["jobId"], timeout=600)
            check("extract sample.rar completes", dto["state"] == "completed", dto)

        # fail + preserve staging + scoped cleanup
        dto = create_job(writer, "extract", path="duplicate.zip", dest="dup-out")
        dto = wait_job(writer, dto["jobId"])
        check("extract fails on duplicate entries", dto["state"] == "failed", dto)
        check("failed extract preserves staging",
              bool(dto["staging"]) and (root / dto["staging"]).is_dir(), dto)
        status, body, _ = request(writer, f"job/{dto['jobId']}/cleanup", method="POST", format="json")
        check("job-scoped cleanup succeeds", status == 200, body[:300])
        check("job-scoped cleanup removes staging",
              not (root / dto["staging"]).exists(), dto)
        status, body, _ = request(writer, f"job/{dto['jobId']}/cleanup", method="POST", format="json")
        check("cleanup is idempotent after cleaned", status == 200, body[:300])

        dto = create_job(writer, "extract", path="slip.zip", dest="slip-out")
        dto = wait_job(writer, dto["jobId"])
        check("extract rejects zip-slip", dto["state"] == "failed" and "越界" in dto["error"], dto)
        check("zip-slip did not create the target", not (root / "slip-out").exists())
        request(writer, f"job/{dto['jobId']}/cleanup", method="POST")

        dto = create_job(writer, "extract", path="link.zip", dest="link-out")
        dto = wait_job(writer, dto["jobId"])
        check("extract rejects archive symlink entries",
              dto["state"] == "failed" and "符号链接" in dto["error"], dto)
        request(writer, f"job/{dto['jobId']}/cleanup", method="POST")

        status, jobs, _ = request(writer, "jobs", format="json")
        check("jobs list is available", status == 200 and len(json.loads(jobs)) > 0, jobs[:300])

        # ------------------------------------------------------- job persistence
        failed_id = dto["jobId"]
        writer.stop()
        writer = None
        writer = Bridge(port, WORK / "known_writer2.json", allow_copy_file=True,
                        allow_copy_dir=True, allow_extract=True, allow_symlink=True,
                        data_home=appdata)
        check("bridge restarts with persisted failed jobs", writer.ready, writer.startup_error)
        status, old, _ = request(writer, f"job/{failed_id}", format="json")
        old_dto = json.loads(old) if status == 200 else {}
        check("persisted failed job survives restart",
              status == 200 and old_dto.get("state") in ("failed", "cleaned"), old[:300])
        status, cleaned, _ = request(writer, f"job/{failed_id}/cleanup", method="POST")
        check("persisted staging can be cleaned after restart", status == 200, cleaned[:300])
        if old_dto.get("staging"):
            check("restart cleanup removed persisted staging",
                  not (root / old_dto["staging"]).exists(), old_dto)

        # ------------------------------------------------------ read-only guard
        reader = Bridge(port, WORK / "known_reader.json", data_home=appdata)
        check("read-only bridge starts", reader.ready, reader.startup_error)
        for endpoint, params in [
            ("copy-file", {"from": "a.txt", "to": "x.txt"}),
            ("copy-dir", {"from": "dir", "to": "xdir"}),
            ("extract", {"path": "sample.zip", "dest": "xzip"}),
            ("symlink", {"path": "xlink", "target": "a.txt"}),
        ]:
            status, body, _ = request(reader, endpoint, method="POST", **params)
            check(f"read-only bridge rejects {endpoint}", status == 400, f"{status} {body[:200]}")

        # ----------------------------------------------------------- audit
        audit_dir = appdata / "SciBridge" / "audit"
        audit = "\n".join(p.read_text(encoding="utf-8") for p in audit_dir.glob("audit-*.log"))
        check("audit records feature operations",
              "copy-file" in audit and "extract" in audit and "symlink" in audit, audit[-1000:])
        check("audit contains no password", PASSWORD not in audit)
    finally:
        for b in (writer, reader):
            if b is not None:
                try: b.stop()
                except Exception: pass
        stop()

    print(f"\n=== {len(PASSED)} passed, {len(FAILED)} failed ===")
    if FAILED:
        print("failed:")
        for name in FAILED: print("  - " + name)
    return 1 if FAILED else 0


if __name__ == "__main__":
    sys.exit(main())
