import gzip
import hashlib
import math
import tempfile
import unittest
from pathlib import Path
from unittest.mock import Mock, patch

import public_results as public


class TableTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.stage = Path(temp.name)
        self.plan = {"semanticId": "0" * 64, "strategies": [2, 7], "boardsPerPreset": 2,
                     "presets": [{"id": "example", "kinds": [[1, 2, 1]]}]}
        self.boards = ["0,0,0,0=000000000003", "0,1,1,0=000000000006"]
        self.games = ["0,0,P01,2,0,1,0,2," + "03" * 32, "0,0,G10,3,1,0,,," + "08" * 32,
                      "0,1,P01,4,2,1,0,4," + "04" * 32, "0,1,G10,5,3,1,3,6," + "09" * 32]
        self.p01 = {"strategy": "P01", "planned": 2, "completed": 2, "callsSum": 6, "missesSum": 2,
                    "b2Count": 2, "m2Sum": 0, "w2StarSum": 6, "d2Sum": 2,
                    "pairedP01": self.pairs(2, 0, 0, 0, 0)}
        self.g10 = {"strategy": "G10", "planned": 2, "completed": 2, "callsSum": 8, "missesSum": 4,
                    "b2Count": 1, "m2Sum": 3, "w2StarSum": 6, "d2Sum": 4,
                    "pairedP01": self.pairs(2, 2, 1, 1, math.sqrt(2))}
        self.group = {"preset": "example", "plannedOrdinals": 2, "strategies": [self.p01, self.g10]}
        self.report = {"presets": [self.group], "plannedGames": 4, "completedGames": 4,
                       "logicalDigest": "f6ff3724e006e8d5b41cd16074f1105ee046a5cedce7d58d6855a4e08213cb60"}

    @staticmethod
    def pairs(n, cost_sum, mean_cost, mean_d2, sd_d2):
        cost = {"n": n, "mean": mean_cost, "sampleSd": 0 if n >= 2 else None}
        return {"count": n, "callDifferenceSum": cost_sum, "missDifferenceSum": cost_sum,
                "meanCallDifference": mean_cost, "meanMissDifference": mean_cost, "calls": cost, "misses": cost,
                "d2": {"n": n, "mean": mean_d2, "sampleSd": sd_d2}}

    def validate(self):
        for filename, header, rows in [
            ("boards", "presetIndex,ordinal,rank,placements", self.boards),
            ("games", "presetIndex,ordinal,strategy,calls,misses,b2Reached,m2,w2Star,traceHash", self.games),
        ]:
            with gzip.open(self.stage / (filename + ".csv.gz"), "wt", newline="") as stream:
                stream.write("\n".join([header, *rows]) + "\n")
        public.validate_tables(self.plan, self.report, self.stage)

    def test_board_validation(self):
        for fields in ("-1,invalid", str(2**128) + ",0=000000000003",
                       "0,0=000000000005", "0,0=000000000003 0=000000000006",
                       "0,0=200000000001", "0,1=000000000003", "0,"):
            with self.subTest(fields=fields), self.assertRaisesRegex(ValueError, "board"):
                self.boards[0] = "0,0," + fields
                self.validate()

    def test_valid_board_with_different_rank_is_rejected_by_store_digest(self):
        self.validate()
        expected = hashlib.sha256(b"".join(hashlib.sha256(
            public.board_record(row.split(","), self.plan["presets"][0]["kinds"])).digest()
            for row in self.boards)).hexdigest()
        public.validate_tables(self.plan, self.report, self.stage, expected)
        self.boards[0] = "0,0,3,0=000000000003"
        self.validate()
        with self.assertRaisesRegex(ValueError, "board digest"):
            public.validate_tables(self.plan, self.report, self.stage, expected)

    def test_verified_rows_and_independent_digest(self):
        self.validate()
        self.games[0] = self.games[0].replace("03" * 32, "0F" * 32)
        with self.assertRaisesRegex(ValueError, "logicalDigest"):
            self.validate()
        self.games[0] = self.games[0][:-1] + " "
        with self.assertRaisesRegex(ValueError, "traceHash"):
            self.validate()

    def test_cost_identity_and_unchanged_trace_do_not_hide_wrong_results(self):
        original = self.games[0]
        for old, new, error in [("P01,2,0", "P01,3,1", "callsSum"),
                                (",1,0,2,", ",0,,,", "b2Count"),
                                (",1,0,2,", ",0,0,2,", "B2 measurements")]:
            with self.subTest(error=error):
                self.games[0] = original.replace(old, new)
                with self.assertRaisesRegex(ValueError, error):
                    self.validate()

    def test_swapping_costs_between_ordinals_preserves_totals_but_changes_pairs(self):
        self.games[1] = self.games[1].replace("G10,3,1,0,,,", "G10,5,3,1,3,6,")
        self.games[3] = self.games[3].replace("G10,5,3,1,3,6,", "G10,3,1,0,,,")
        with self.assertRaisesRegex(ValueError, "paired calls sample SD"):
            self.validate()

    def test_conditional_sums_and_unconditional_d2(self):
        original = self.games[2]
        for new, error in [(",1,1,4,", "m2Sum"), (",1,0,5,", "w2StarSum")]:
            with self.subTest(error=error):
                self.games[2] = original.replace(",1,0,4,", new)
                with self.assertRaisesRegex(ValueError, error):
                    self.validate()
        self.games[2] = original
        self.g10["d2Sum"] += 1
        with self.assertRaisesRegex(ValueError, "d2Sum"):
            self.validate()

    def test_one_board_with_and_without_p01(self):
        self.plan["boardsPerPreset"] = self.group["plannedOrdinals"] = 1
        self.boards = self.boards[:1]
        self.games = self.games[:2]
        self.report.update(completedGames=2, plannedGames=2,
                           logicalDigest="c455895e6191ebeae86152b2b61d3dd1c68e63a11dc349625b47a93ea5c932ab")
        self.p01.update(planned=1, completed=1, callsSum=2, missesSum=0, b2Count=1, w2StarSum=2, d2Sum=0,
                        pairedP01=self.pairs(1, 0, 0, 0, None))
        self.g10.update(planned=1, completed=1, callsSum=3, missesSum=1, b2Count=0, m2Sum=0, w2StarSum=0, d2Sum=0,
                        pairedP01=self.pairs(1, 1, 1, 0, None))
        self.validate()
        self.plan["strategies"] = [7]
        self.group["strategies"] = [self.g10]
        self.games = self.games[1:]
        self.g10["pairedP01"] = self.pairs(0, None, None, None, None)
        self.report.update(plannedGames=1, completedGames=1,
                           logicalDigest="4f4300215e911e769fefa0a45a9296f82a1b4dbe0b97f4cf965cd8ea01314fef")
        self.validate()


class EvidenceTests(unittest.TestCase):
    def test_transient_windows_rename_failure_retries_without_replacing_output(self):
        source, destination = Mock(), Mock()
        busy = PermissionError("busy")
        busy.winerror = 5
        destination.exists.return_value = False
        source.rename.side_effect = [busy, None]
        with patch.object(public.time, "sleep") as sleep:
            public.publish_directory(source, destination)
            sleep.assert_called_once()
        self.assertEqual(source.rename.call_count, 2)
        source.rename.reset_mock()
        source.rename.side_effect = busy
        destination.exists.side_effect = [False, True]
        with patch.object(public.time, "sleep"), self.assertRaisesRegex(ValueError, "already exists"):
            public.publish_directory(source, destination)
        source.rename.assert_called_once_with(destination)

    def test_recorded_run_rejects_changed_evidence_and_cross_run_files(self):
        with tempfile.TemporaryDirectory() as temporary:
            directory = Path(temporary)
            build, stage, run = [directory / n for n in ("build", "segment-00000", "run")]
            for path in (build, stage, run):
                path.mkdir()
            public.write(build / "build.json", {"sourceCommit": "example"})
            (run / "plan.json").write_bytes(b"plan A")
            for name in ("stdout.jsonl", "stderr.jsonl"):
                (stage / name).write_bytes(b"")
            item = {"operation": "run", "before": {}, "after": public.snapshot(run),
                    "buildReceiptSha256": public.digest(build / "build.json"),
                    "logsSha256": public.log_hashes(stage), "exitCode": 2}
            public.write(stage / "invocation.json", item)
            self.assertEqual([item], public.history(directory, build))
            with self.assertRaisesRegex(ValueError, "no successful"):
                public.export(directory, build, {}, [item], {}, directory / "package")
            (run / "plan.json").write_bytes(b"plan B")
            with self.assertRaisesRegex(ValueError, "differs"):
                public.history(directory, build)
            (stage / "stdout.jsonl").write_bytes(b"replacement")
            with self.assertRaisesRegex(ValueError, "mismatched"):
                public.history(directory, build)

    def test_failed_export_releases_lock_and_preserves_existing_destination(self):
        with tempfile.TemporaryDirectory() as temporary:
            directory = Path(temporary)
            destination = directory / "existing"
            destination.write_bytes(b"original")
            with self.assertRaisesRegex(ValueError, "already exists"):
                with public.lock(directory):
                    public.export(directory, directory, {}, [], {}, destination)
            with public.lock(directory):
                self.assertEqual(b"original", destination.read_bytes())


if __name__ == "__main__":
    unittest.main()
