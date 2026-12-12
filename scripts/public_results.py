"""Build, record and export verified SchaleImRunner results (Python 3.11+)."""

import argparse
import csv
import gzip
import hashlib
import json
import math
import platform
import re
import shutil
import struct
import subprocess
import sys
import tempfile
import time
import zipfile
from collections import Counter
from contextlib import contextmanager
from datetime import datetime, timezone
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
BASE = ROOT / "artifacts" / "public-results"
BOOKS = "data/opening-books/depth4"
DLL = "SchaleImRunner.dll"
PROCESS_MEMORY_GIB = 24
PRESETS = "PS09,PS10,PS11,PS13,PS17,PS18,PS20"
STRATEGIES = "G10,C06,P01,L06,L08,L15,H11"
STRATEGY_BY_ID = ("G07", "C06", "P01", "L06", "L08", "L15", "H11", "G10")
STANDARD = {"pilot": (202611290500, 500), "main": (2026112910000, 10000)}
FILES = ("plan.json", "boards.csv.gz", "games.csv.gz", "report.json", "provenance.json")
EVIDENCE = ("operation options startedUtc endedUtc exitCode status reason runtime os architecture cpu "
            "gpuInventoryNameDriver cuda replayedEvents verifiedSelections bookHits bookMisses "
            "logsSha256 buildReceiptSha256").split()


def require(condition, message):
    if not condition:
        raise ValueError(message)


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def load(path):
    return json.loads(path.read_bytes())


def write(path, obj):
    with path.open("x", encoding="utf-8", newline="\n") as stream:
        json.dump(obj, stream, ensure_ascii=False, indent=2, allow_nan=False)
        stream.write("\n")


def output(*args, cwd=ROOT):
    return subprocess.check_output(args, cwd=cwd, text=True, encoding="utf-8").strip()


def now():
    return datetime.now(timezone.utc).isoformat()


@contextmanager
def lock(directory):
    marker = directory / "capture.lock"
    marker.touch(exist_ok=False)
    try:
        yield
    finally:
        marker.unlink()


def inputs(build):
    books = build / "source" / BOOKS
    manifest = books / "manifest.json"
    listed = load(manifest)["Files"]
    actual = {p.name: digest(p) for p in books.glob("*.book.json")}
    require(len(actual) == len(listed) == 28 and
            actual == {e["File"]: e["Sha256"].lower() for e in listed},
            "Opening books differ from the depth-4 manifest.")
    published = build / "bin"
    binaries = {p.relative_to(published).as_posix(): digest(p)
                for p in sorted(published.rglob("*")) if p.is_file()}
    require(DLL in binaries, "Runner DLL missing.")
    return {"runnerSha256": binaries[DLL], "publishedFiles": binaries,
            "manifestSha256": digest(manifest), "bookFiles": actual}


def launch(build, stage, args):
    with (stage / "stdout.jsonl").open("xb") as out, (stage / "stderr.jsonl").open("xb") as err:
        proc = subprocess.Popen(["dotnet", build / "bin" / DLL, *args],
                                cwd=build / "source", stdout=out, stderr=err)
        try:
            return proc.wait()
        except KeyboardInterrupt:
            # The foreground CLI also received Ctrl+C; let it commit its stop and close logs.
            return proc.wait()


def log_hashes(stage):
    return {n: digest(stage / n) for n in ("stdout.jsonl", "stderr.jsonl")}


def logs(stage):
    for name in ("stdout.jsonl", "stderr.jsonl"):
        with (stage / name).open(encoding="utf-8-sig") as stream:
            for line in stream:
                if line.strip():
                    yield json.loads(line)


def prepare(commit, build):
    if build.exists():
        checked_build(build, commit)
        return
    temp = Path(tempfile.mkdtemp(prefix="build-", dir=BASE))
    source = temp / "source"
    archive = temp / "source.zip"
    subprocess.run(["git", "archive", "--format=zip", "-o", archive, commit], cwd=ROOT, check=True)
    with zipfile.ZipFile(archive) as packaged:
        packaged.extractall(source)
    archive.unlink()
    with (temp / "build.log").open("xb") as stream:
        subprocess.run(["dotnet", "publish", "src/SchaleImRunner", "-c", "Release", "-o",
                        temp / "bin", "-p:SourceRevisionId=" + commit], cwd=source,
                       stdout=stream, stderr=subprocess.STDOUT, check=True)
    libraries = load(source / "src/SchaleImRunner/obj/project.assets.json")["libraries"]
    packages = sorted(name for name, library in libraries.items() if library["type"] == "package")
    pinned = inputs(temp)
    start = now()
    require(launch(temp, temp, ["verify-books", "--directory", BOOKS, "--process-memory-gib", str(PROCESS_MEMORY_GIB)]) == 0,
            "verify-books failed: " + str(temp))
    verified = [Path(row["path"]).name for row in logs(temp)
                if row["Category"] == "SchaleImRunner.RunnerCommands" and row.get("Event") == "BookVerified"]
    require(sorted(verified) == sorted(pinned["bookFiles"]) and inputs(temp) == pinned,
            "verify-books did not verify the complete pinned catalog.")
    write(temp / "build.json", {"sourceCommit": commit, "sdk": output("dotnet", "--version", cwd=source),
                                "nugetPackages": packages, "inputs": pinned,
                                "verifyBooks": {"startedUtc": start, "endedUtc": now(),
                                "exitCode": 0, "logsSha256": log_hashes(temp)}})
    publish_directory(temp, build)


def publish_directory(source, destination):
    # Windows may briefly retain a handle after dotnet exits. Never replace an existing build.
    for attempt in range(7):
        require(not destination.exists(), "Output directory already exists.")
        try:
            source.rename(destination)
            return
        except PermissionError as exc:
            if attempt == 6 or getattr(exc, "winerror", None) not in (5, 32):
                raise
            time.sleep(0.1 * 2**attempt)


def checked_build(build, commit):
    receipt = load(build / "build.json")
    require(receipt["sourceCommit"] == commit and receipt["inputs"] == inputs(build)
            and receipt["verifyBooks"]["logsSha256"] == log_hashes(build),
            "Pinned build, books or verification logs changed.")
    return receipt


def snapshot(run):
    paths = [run / name for name in ("plan.json", "boards.bin", "events.bin", "report.json")]
    return {p.name: digest(p) for p in [*paths, *sorted(run.glob("result-*.json"))] if p.is_file()}


def gpu_inventory():
    try:
        return output("nvidia-smi", "--query-gpu=name,driver_version", "--format=csv,noheader").splitlines()
    except (FileNotFoundError, subprocess.CalledProcessError):
        return None


def cpu_model():
    if platform.system() == "Windows":
        import winreg
        try:
            with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE,
                                r"HARDWARE\DESCRIPTION\System\CentralProcessor\0") as key:
                return winreg.QueryValueEx(key, "ProcessorNameString")[0].strip()
        except OSError:
            pass
    return platform.processor() or None


def run_segment(build, receipt, directory, stage, operation, options):
    run = directory / "run"
    args = [operation, "--directory", str(run), "--opening-books", BOOKS]
    for key, value in options.items():
        args.extend(["--" + key, str(value)])
    if operation == "verify":
        args.extend(["--export-tables", str(stage / "tables")])
    before = snapshot(run)
    inventory = gpu_inventory()
    start = now()
    code = launch(build, stage, args)
    end = now()
    checked_build(build, receipt["sourceCommit"])
    after = snapshot(run)
    rows = list(logs(stage))
    coord = [r for r in rows if r["Category"] == "SchaleImRunner.Execution.RunCoordinator"]
    start_row, = [r for r in coord if r.get("Event") == "RunStarted"]
    stop, = [r for r in coord if r.get("Event") == "RunStopped"]
    require(start_row["verifyOnly"] == (operation == "verify") and start_row["resume"] == (operation != "run"),
            "Unexpected runner operation.")
    status = stop["status"]
    require(code == {"Succeeded": 0, "Incomplete": 2, "Failed": 1}[status], "CLI status disagrees with exit code.")
    counters = {k: stop["cuda" + k] for k in
                ("Executions", "CpuSelections", "UnsupportedRequests", "UnavailableRequests", "CapacityRejections")}
    replay = [r["replayedEvents"] for r in coord if r.get("Event") == "ReplayCompleted"]
    checked = [r["verifySelections"] for r in coord if r.get("Event") == "ReplayStarted"]
    book_event = "ReplayCompleted" if operation == "verify" else "OwnersStopped"
    book_use = [r for r in coord if r.get("Event") == book_event]
    entry = {"operation": operation, "options": options, "startedUtc": start, "endedUtc": end,
             "exitCode": code, "status": status, "reason": stop["reason"],
             "runtime": start_row["runtime"], "os": platform.system() + " " + platform.version(),
             "architecture": platform.machine(), "cpu": cpu_model(), "gpuInventoryNameDriver": inventory,
             "cuda": counters, "replayedEvents": replay[-1] if replay else None,
             "verifiedSelections": checked == [True] and len(replay) == 1,
             "bookHits": book_use[-1]["bookHits"] if book_use else None,
             "bookMisses": book_use[-1]["bookMisses"] if book_use else None,
             "logsSha256": log_hashes(stage), "buildReceiptSha256": digest(build / "build.json"),
             "before": before, "after": after}
    if operation == "verify":
        require(code == 0 and entry["verifiedSelections"] and entry["bookHits"] == 0
                and entry["replayedEvents"] > 0 and before == after,
                "Selection replay did not verify the unchanged complete run.")
        digest_row, = [r for r in coord if r.get("Event") == "TablesVerified"]
        entry["boardDigest"] = digest_row["boardDigest"]
        require(re.fullmatch(r"[0-9A-F]{64}", entry["boardDigest"]), "Missing board digest.")
    write(stage / "invocation.json", entry)
    return entry


def history(directory, build):
    previous = {}
    entries = []
    for i, stage in enumerate(sorted(directory.glob("segment-*"))):
        item = load(stage / "invocation.json")
        require(stage.name == f"segment-{i:05d}" and item["operation"] == ("run" if i == 0 else "resume")
                and item["buildReceiptSha256"] == digest(build / "build.json")
                and item["logsSha256"] == log_hashes(stage) and item["before"] == previous
                and (not entries or entries[-1]["exitCode"] == 2),
                "Invocation history is incomplete or mismatched.")
        previous = item["after"]
        entries.append(item)
    require(previous == snapshot(directory / "run"), "Saved run differs from the recorded invocation.")
    return entries


def public_report(report):
    keep = ("semanticId planIdentity boardCommitHash journalCommitHash status reason provisional "
            "plannedGames completedGames historicalFailures logicalDigest").split()
    result = {"format": "schaleim-public-report/v1", **{k: report[k] for k in keep}, "presets": []}
    result["timingTotals"] = {k: report["timingTotals"][k] for k in
                              ("preparationSeconds initialReplaySeconds playSeconds cleanupSeconds "
                               "segments resumedSegments unknownAttemptSegments").split()}
    measures = ("strategy planned completed callsSum missesSum meanCalls meanMisses callsHistogram "
                "missesHistogram b2Count b2Frequency m2Sum conditionalMeanM2 w2StarSum conditionalMeanW2Star "
                "d2Sum meanD2 callsDistribution missesDistribution m2Distribution m2Plus2Distribution "
                "w2StarDistribution d2Distribution missTailProbabilities pairedP01").split()

    def attempts(row):
        source = row["attempts"]
        counts = ("completed failed interrupted completedBoards failedBoards interruptedBoards "
                  "unrun retries unknownElapsed failureCategories").split()
        totals = {k: source[k] for k in counts}
        for k in ("preparationSeconds playSeconds allPreparationSeconds allPlaySeconds "
                  "failedPreparationSeconds failedPlaySeconds interruptedPreparationSeconds interruptedPlaySeconds").split():
            totals[k] = {stat: source[k][stat] for stat in ("n", "unknown", "knownSeconds", "mean", "p95", "p99", "max")}
        return totals

    result["attempts"] = attempts(report)
    for preset in report["presets"]:
        result["presets"].append({"preset": preset["preset"], "plannedOrdinals": preset["plannedOrdinals"],
                                  "strategies": [{**{k: row[k] for k in measures}, "attempts": attempts(row)}
                                                 for row in preset["strategies"]]})
    return result


def validate_pairs(paired, histograms, expected_count, label):
    require(paired["count"] == expected_count, f"{label}: paired count differs.")
    for metric, histogram in histograms.items():
        count = histogram.total()
        total = sum(x * n for x, n in histogram.items())
        mean = total / count if count else None
        stats = paired[metric]
        require(stats["n"] == count == expected_count and stats["mean"] == mean,
                f"{label}: paired {metric} count or mean differs.")
        if metric in ("calls", "misses"):
            name = "Call" if metric == "calls" else "Miss"
            require(paired[name.lower() + "DifferenceSum"] == (total if count else None)
                    and paired["mean" + name + "Difference"] == mean, f"{label}: paired {metric} differs.")
        if count < 2:
            require(stats["sampleSd"] is None, f"{label}: unexpected paired {metric} sample SD.")
        else:
            sd = math.sqrt(sum(n * (x - mean) ** 2 for x, n in histogram.items()) / (count - 1))
            require(stats["sampleSd"] is not None and math.isclose(stats["sampleSd"], sd),
                    f"{label}: paired {metric} sample SD differs.")


def board_record(board, kinds):
    """Reconstruct exactly the little-endian board record hashed by BoardStore."""
    rank, layout = board[2:]
    require(re.fullmatch(r"0|[1-9][0-9]{0,38}", rank) and int(rank) < 2**128, "Invalid board rank.")
    counts = [0] * len(kinds)
    occupied = 0
    items = []
    for field in layout.split(" ") if layout else ():
        require(re.fullmatch(r"[0-2]=[0-9A-F]{12}", field), "Invalid board placement.")
        kind, mask = int(field[0]), int(field[2:], 16)
        require(kind < len(kinds) and 0 < mask < 2**45 and not mask & occupied,
                "Unknown, overlapping or out-of-bounds board placement.")
        h, w, _ = kinds[kind]
        first = (mask & -mask).bit_length() - 1
        row, col = divmod(first, 9)
        require(any(row + a <= 5 and col + b <= 9 and
                    mask == sum(((1 << b) - 1) << (first + 9 * j) for j in range(a))
                    for a, b in ((h, w), (w, h))), "Wrong board placement shape.")
        counts[kind] += 1
        occupied |= mask
        items.append((kind, mask))
    require(counts == [n for _, _, n in kinds] and items == sorted(items),
            "Wrong board item counts or order.")
    return (struct.pack("<ii", int(board[0]), int(board[1])) + int(rank).to_bytes(16, "little")
            + struct.pack("<i", len(items)) + b"".join(struct.pack("<iQ", *item) for item in items))


def validate_tables(plan, report, stage, board_digest=None):
    records = hashlib.sha256()
    ids, nboards = plan["strategies"], plan["boardsPerPreset"]
    require(ids and all(type(i) is int and 0 <= i < len(STRATEGY_BY_ID) for i in ids)
            and ids == sorted(set(ids)), "Invalid plan strategy IDs.")
    names = [STRATEGY_BY_ID[i] for i in ids]
    # RunPlan.SemanticId contains the UTF-8 bytes of its hexadecimal identifier.
    logical = hashlib.sha256(plan["semanticId"].encode("ascii"))
    rows = nboards * len(plan["presets"]) * len(ids)
    require(report["plannedGames"] == report["completedGames"] == rows, "Total game counts differ.")
    with gzip.open(stage / "boards.csv.gz", "rt", encoding="utf-8", newline="") as b, \
         gzip.open(stage / "games.csv.gz", "rt", encoding="utf-8", newline="") as g:
        boards, games = csv.reader(b), csv.reader(g)
        require(next(boards, None) == "presetIndex ordinal rank placements".split()
                and next(games, None) == "presetIndex ordinal strategy calls misses b2Reached m2 w2Star traceHash".split(),
                "Unexpected table headers.")
        for i, (preset, group) in enumerate(zip(plan["presets"], report["presets"], strict=True)):
            require(preset["id"] == group["preset"] and group["plannedOrdinals"] == nboards
                    and [s["strategy"] for s in group["strategies"]] == names, "Preset or strategy plan differs.")
            area = sum(h * w * n for h, w, n in preset["kinds"])
            totals = {name: Counter() for name in names}
            pairs = {name: {k: Counter() for k in ("calls", "misses", "d2")} for name in names}
            for ordinal in range(nboards):
                board = next(boards, [])
                key = [str(i), str(ordinal)]
                require(len(board) == 4 and board[:2] == key, f"Missing or incorrect board key {key}.")
                records.update(hashlib.sha256(board_record(board, preset["kinds"])).digest())
                values = {}
                for strategy_id, name in zip(ids, names):
                    game = next(games, [])
                    require(len(game) == 9 and game[:3] == [*key, name], f"Missing or incorrect game key {key} {name}.")
                    calls, misses = int(game[3]), int(game[4])
                    reached, m2, w2, trace = game[5:]
                    require(0 <= misses <= calls <= 45 and calls == area + misses, "Game cost differs.")
                    require(reached in ("0", "1"), "Invalid b2Reached.")
                    sums = totals[name]
                    sums["completed"] += 1
                    sums["callsSum"] += calls
                    sums["missesSum"] += misses
                    d2 = 0
                    if reached == "1":
                        m2, w2 = int(m2), int(w2)
                        require(0 <= m2 <= misses and 2 <= w2 <= 23, "Invalid B2 measurements.")
                        sums["b2Count"] += 1
                        sums["m2Sum"] += m2
                        sums["w2StarSum"] += w2
                        d2 = w2 - 2
                        sums["d2Sum"] += d2
                    else:
                        require(m2 == w2 == "", "Unexpected B2 measurements.")
                    values[name] = (calls, misses, d2)
                    require(re.fullmatch(r"[0-9A-Fa-f]{64}", trace), "Invalid game traceHash.")
                    # RunReport.LogicalDigest encodes three little-endian Int32s and a terminal byte.
                    logical.update(struct.pack("<iiiB", i, ordinal, strategy_id, 1) + bytes.fromhex(trace))
                if "P01" in values:
                    for name, measured in values.items():
                        for metric, x, baseline in zip(("calls", "misses", "d2"), measured, values["P01"]):
                            pairs[name][metric][x - baseline] += 1
            for strategy in group["strategies"]:
                name = strategy["strategy"]
                label = f"{group['preset']}/{name}"
                require(strategy["planned"] == nboards, f"{label}: planned count differs.")
                for k in ("completed", "callsSum", "missesSum", "b2Count", "m2Sum", "w2StarSum", "d2Sum"):
                    require(totals[name][k] == strategy[k], f"{label}: {k} differs from CSV.")
                validate_pairs(strategy["pairedP01"], pairs[name], nboards if "P01" in names else 0, label)
        require(next(boards, None) is None and next(games, None) is None, "Extra rows in tables.")
    if board_digest is not None:
        require(records.hexdigest() == board_digest.lower(), "CSV board digest differs from verified store.")
    require(logical.hexdigest() == report["logicalDigest"].lower(), "CSV trace hashes differ from logicalDigest.")


def export(directory, build, receipt, entries, options, destination):
    require(not destination.exists(), "Output directory already exists.")
    require(entries and entries[-1]["exitCode"] == 0, "Run has no successful final invocation.")
    stage = Path(tempfile.mkdtemp(prefix="verify-", dir=directory))
    verified = run_segment(build, receipt, directory, stage, "verify", options)
    require(verified["before"] == entries[-1]["after"], "Run changed before verification.")
    run, package = directory / "run", stage / "tables"
    regenerated = stage / "report"
    regenerated.mkdir()
    require(launch(build, regenerated, ["report", "--directory", str(run), "--process-memory-gib", str(PROCESS_MEMORY_GIB)]) == 0
            and snapshot(run) == verified["after"], "Saved-result report regeneration failed or changed the run.")
    report = public_report(load(run / "report.json"))
    plan = load(run / "plan.json")
    requested = entries[0]["options"]
    require(report["planIdentity"].lower() == digest(run / "plan.json") and plan["semanticId"] == report["semanticId"]
            and report["status"] == "Succeeded" and report["reason"] == "None" and not report["provisional"]
            and plan["seed"] == requested["seed"] and plan["boardsPerPreset"] == requested["boards"]
            and {p["id"] for p in plan["presets"]} == set(requested["presets"].split(","))
            and all({s["strategy"] for s in p["strategies"]} == set(requested["strategies"].split(","))
                    for p in report["presets"])
            and report["completedGames"] == report["plannedGames"] ==
            plan["boardsPerPreset"] * len(plan["presets"]) * len(plan["strategies"]),
            "Run, invocation and complete report disagree.")
    if directory.name in STANDARD:
        require((requested["seed"], requested["boards"]) == STANDARD[directory.name] and
                requested["presets"] == PRESETS and requested["strategies"] == STRATEGIES,
                "Named benchmark does not match its predeclared plan.")
        require(sum(e["cuda"]["Executions"] for e in entries) > 0 and verified["cuda"]["Executions"] > 0,
                "Benchmark requires observed CUDA execution for both play and selection replay.")
    validate_tables(plan, report, package, verified["boardDigest"])
    shutil.copyfile(run / "plan.json", package / "plan.json")
    write(package / "report.json", report)
    write(package / "provenance.json",
          {"format": "schaleim-public-provenance/v1", "runId": plan["runId"], "sourceCommit": receipt["sourceCommit"],
           "sdk": receipt["sdk"], "nugetPackages": receipt["nugetPackages"], "configuration": "Release",
           "runnerSha256": receipt["inputs"]["runnerSha256"],
           "openingBooks": BOOKS, "manifestSha256": receipt["inputs"]["manifestSha256"],
           "bookFilesSha256": receipt["inputs"]["bookFiles"], "verifyBooks": receipt["verifyBooks"],
           "buildReceiptSha256": digest(build / "build.json"), "rawFilesSha256": verified["after"],
           "reportRegeneration": {"exitCode": 0, "logsSha256": log_hashes(regenerated)},
           "invocations": [{k: e[k] for k in EVIDENCE} for e in [*entries, verified]]})
    hashes = {n: digest(package / n) for n in FILES}
    with (package / "SHA256SUMS.txt").open("x", encoding="ascii", newline="\n") as out:
        for name, value in hashes.items():
            out.write(f"{value}  {name}\n")
    require(set(p.name for p in package.iterdir()) == {*FILES, "SHA256SUMS.txt"}, "Unexpected package file.")
    destination.parent.mkdir(parents=True, exist_ok=True)
    publish_directory(package, destination)
    print(destination)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("books")
    for operation in ("run", "resume", "export"):
        cmd = commands.add_parser(operation)
        cmd.add_argument("label")
        if operation == "run":
            cmd.add_argument("--seed", type=int, required=True)
            cmd.add_argument("--boards", type=int, required=True)
            cmd.add_argument("--presets", default=PRESETS)
            cmd.add_argument("--strategies", default=STRATEGIES)
        if operation != "export":
            cmd.add_argument("--time-limit-seconds", type=int, default=0)
        else:
            cmd.add_argument("--private", action="store_true", help="write the same package under artifacts")
    args = parser.parse_args()
    require(0 <= getattr(args, "time_limit_seconds", 0) <= 4294967, "Time limit must be 0..4294967 seconds.")
    commit = output("git", "rev-parse", "HEAD")
    require(not output("git", "status", "--porcelain", "--untracked-files=all", "--", ".", ":(exclude)results/**"),
            "Commit the source and scripts before recording evidence.")
    BASE.mkdir(parents=True, exist_ok=True)
    build = BASE / ("build-" + commit)
    if args.command == "books":
        prepare(commit, build)
        print(build)
        return 0
    require(re.fullmatch(r"[a-z][a-z0-9_-]{0,49}", args.label) and not args.label.startswith("build-"),
            "Invalid run label.")
    if args.command == "export":
        require(args.label in STANDARD or args.private, "Diagnostic packages require --private.")
    directory = BASE / args.label
    receipt = checked_build(build, commit)
    options = {"workers": 8, "continuation-roots": 2, "process-memory-gib": PROCESS_MEMORY_GIB, "device": "cuda",
               "time-limit-seconds": getattr(args, "time_limit_seconds", 0)}
    if args.command == "run":
        if args.label in STANDARD:
            require((args.seed, args.boards) == STANDARD[args.label]
                    and args.presets == PRESETS and args.strategies == STRATEGIES, "Benchmark plan differs.")
        require(0 <= args.seed < 2**64 and args.boards > 0, "Invalid seed or board count.")
        options.update(seed=args.seed, boards=args.boards, presets=args.presets, strategies=args.strategies)
        directory.mkdir()
    with lock(directory):
        entries = history(directory, build)
        if args.command == "export":
            destination = (directory / "package") if args.private else (ROOT / "results" / args.label)
            export(directory, build, receipt, entries, options, destination)
        else:
            require(args.command == "run" or entries and entries[-1]["exitCode"] == 2
                    and "plan.json" in entries[-1]["after"], "No recorded incomplete plan to resume.")
            stage = directory / f"segment-{len(entries):05d}"
            stage.mkdir()
            options["active-games"] = 64
            entry = run_segment(build, receipt, directory, stage, args.command, options)
            print(f"{args.command} {entry['status']} ({entry['reason']}): {stage}")
            return entry["exitCode"]
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (OSError, ValueError, KeyError, StopIteration, subprocess.SubprocessError) as exc:
        sys.exit(f"public_results: {exc}")
