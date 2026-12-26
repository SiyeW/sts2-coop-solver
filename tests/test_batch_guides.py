import importlib
import sys
import unittest
from tempfile import TemporaryDirectory
from unittest.mock import Mock
from types import SimpleNamespace
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts"))
DelayedGuides = importlib.import_module("multi-batch").DelayedGuides


class GuideTests(unittest.TestCase):
    def test_same_board_retry_cannot_enqueue_twice_after_a_long_frame(self):
        cls = importlib.import_module("multi-batch").Coordinator
        c = cls.__new__(cls)
        c.battle, c.sequence, c.pending = 1, 108, 0
        c.args = SimpleNamespace(mode="serial", benchmark_seconds=0)
        c.battles = [dict(work=1000000)]
        c.stress, c.last_board, c.issued = None, None, set()
        c.states = [
            dict(battle=1, detail=dict(board="board1", round=1, step=0, move=move,
                 openingChoice=False, menu=False, hold="None", canAct=True, prompts=[]))
            for move in [None, "card"]
        ]
        with TemporaryDirectory() as directory:
            c.work = Path(directory)
            c.coordinate()
            self.assertEqual(c.pending, 109)
            c.deadline = 0  # Guest is still inside the original request.
            c.coordinate()
            self.assertEqual(c.pending, 109)
            c.issued.add((1, 109))
            c.deadline = 0
            c.coordinate()
            self.assertEqual(c.sequence, 109)
            for state in c.states:
                state["detail"]["board"] = "board2"
            c.coordinate()
            self.assertEqual(c.pending, 110)
            c.publish(None, {})
            c.coordinate()
            self.assertEqual(c.pending, 112)

    def test_tree_audit_distinguishes_missing_comparisons_and_wrong_rows(self):
        audit = importlib.import_module("multi-batch").audit_tree
        errors = []
        lines = [b'{"kind":"tree_return"}',
                 b'{"kind":"tree_audit","data":{"terminal":true,"actions":true,"rounds":true}}']
        report = audit(lines, lambda kind, detail: errors.append(kind))
        self.assertEqual((report["compared"], errors), (1, []))
        audit(lines[:1], lambda kind, detail: errors.append(kind))
        audit([lines[0], lines[1].replace(b'"rounds":true', b'"rounds":false')],
              lambda kind, detail: errors.append(kind))
        self.assertEqual(errors, ["opening-return-incomplete", "opening-return-mismatch"])

    def test_tree_audit_preserves_first_board_difference_even_when_replay_succeeds(self):
        audit = importlib.import_module("multi-batch").audit_tree
        report = audit([b'{"kind":"tree_mismatch","data":{"index":1,"why":"draw count"}}',
                        b'{"kind":"tree_mismatch","data":{"index":3}}',
                        b'{"kind":"tree_resume"}'], lambda kind, detail: self.fail(kind))
        self.assertEqual((report["boardDifferences"], report["resumed"]), (2, 1))
        self.assertEqual(report["firstBoardDifference"]["why"], "draw count")

    def test_delayed_end_needs_exact_click_all_marks_and_recovery(self):
        def check(shown="EndTurn", marked=(0, 1), recovered=True, action_id=19):
            watch = DelayedGuides(2)
            cue = dict(Kind="EndTurn", Owner=1000)
            for seat in range(2):
                watch.observe(dict(battle=1, seat=seat, kind="action", detail=dict(detail=dict(
                    actionId=19, followed=False, actual=dict(seat=2, Kind="end")))),
                    dict(lastIssue=dict(move=cue), guideBeforeIssue=dict(move=cue),
                         shownAtIssue=dict(action=shown, seat=2)))
                watch.observe(dict(battle=1, seat=seat, kind="route-departure", detail=dict(detail=dict(
                    EarlyEndDeparture=True, battleDeviations=[dict(ActionId=action_id)]))))
                if seat in marked:
                    watch.observe(dict(battle=1, seat=seat, kind="state",
                                       detail=dict(deviations=[19], liveLoss=5, settling=not recovered)))
            errors = []
            watch.validate(lambda kind, *args: errors.append(kind))
            return errors
        self.assertEqual(check(), [])
        self.assertEqual(check(shown="Potion"), ["unexpected-action"])
        self.assertEqual(check(marked=(0,)), ["missing-deviation"])
        self.assertEqual(check(recovered=False), ["missing-recovery"])
        self.assertEqual(check(action_id=18), ["route-departure"])

    def test_previous_opening_offer_requires_continuity_and_flash(self):
        coordinator = importlib.import_module("multi-batch").Coordinator
        def replay(visible, increased):
            c = coordinator.__new__(coordinator)
            c.states, c.accepted_openings, c.opening_offers = {}, {}, {}
            errors = []
            c.error = lambda kind, *args: errors.append(kind)
            def show(slots, loss, marked=False):
                event = dict(kind="state", seat=2, detail=dict(live=True, plan="胜" if loss else None,
                    receipt="1001/0/GAMBLING_CHIP/" + slots, liveLoss=loss, lossIncreased=marked))
                c.check_opening(event)
                c.states[2] = event
            show("0,1", 19)
            show("0,3,4", 13)
            c.check_opening(dict(kind="opening_answer", seat=2,
                detail=dict(detail=dict(NetId=1001, source="GAMBLING_CHIP", selected=[0, 1]))))
            show("0,1", visible, increased)
            return errors
        self.assertEqual(replay(19, True), [])
        self.assertEqual(replay(None, False), ["opening-choice-gap"])
        self.assertEqual(replay(19, False), ["opening-choice-mismatch"])

    def test_forced_input_still_requires_marking_and_recovery(self):
        watch = DelayedGuides(2)
        key = (1, 3)
        watch.reports[key] = {i: dict(actual=dict(seat=2), followed=False) for i in (0, 1)}
        def check(forced):
            errors = []
            watch.validate(lambda kind, *args: errors.append(kind), forced=forced)
            return errors
        self.assertEqual(check({(1, 4)}), ["unexpected-action"])
        self.assertEqual(check({key}), ["missing-deviation"])
        watch.marked[key] = {0, 1}
        self.assertEqual(check({key}), ["missing-recovery"])
        watch.recovered.add(key)
        self.assertEqual(check({key}), [])

    def test_host_failure_precedes_lobby_ready(self):
        with TemporaryDirectory() as folder:
            trace = Path(folder) / "events.jsonl"
            trace.write_text('{"kind":"listening"}\n', encoding="utf8")
            trace.with_name("game.log").write_bytes(b"ERROR: Couldn't create an ENet host.")
            client = Mock()
            client.poll.return_value = None
            with self.assertRaisesRegex(RuntimeError, "host creation failed"):
                importlib.import_module("multi-batch").wait_for_host(client, trace)

    def test_exit_identifies_process_and_preserves_last_observation(self):
        context = importlib.import_module("multi-batch").exit_context
        game = Mock(pid=73)
        game.poll.return_value = 3221226356
        host = context(0, game, None, {"board": {"round": 5}})
        self.assertEqual((host["role"], host["pid"], host["clientHex"]), ("host", 73, "0xC0000374"))
        self.assertEqual(host["lastObserved"]["board"]["round"], 5)
        game.poll.return_value = None
        server = Mock(pid=86)
        server.poll.return_value = 1
        guest = context(2, game, server, {})
        self.assertEqual((guest["role"], guest["player"], guest["serverPid"], guest["clientHex"]),
                         ("guest", 3, 86, None))

    def test_failed_join_returns_without_waiting_for_process_exit(self):
        with TemporaryDirectory() as folder:
            trace = Path(folder) / "events.jsonl"
            trace.write_text('{"kind":"boot"}\n', encoding="utf8")
            trace.with_name("game.log").write_bytes(b"ClientConnectionFailedException: Could not connect")
            client = Mock()
            client.poll.side_effect = [None, 0]
            with self.assertRaisesRegex(RuntimeError, "local lobby connection failed"):
                importlib.import_module("multi-batch").wait_for_host(client, trace)
            client.poll.assert_called_once()

    def reports(self, marked=(0, 1), recovered=True, host=False, completed=None, actual_picks=None, **changes):
        watch = DelayedGuides(2)
        actual = dict(seat=2, Kind="card", cardOrPotion="STRIKE", Target=4, cardState="same")
        cue = dict(Kind="Card", Source="STRIKE", Target=4, Digest="same")
        head = dict(seat=2, action="Card", cardOrPotion="STRIKE", target=4,
                    CardStateDigest="same", picks=[])
        head.update(changes)
        for viewer in (0, 1):
            action = dict(actionId=3, actual=actual, picks=actual_picks, followed=host if viewer==0 else False)
            watch.observe(dict(battle=1, seat=viewer, kind="action", detail=dict(detail=action)),
                          dict(lastIssue=dict(move=cue), shownAtIssue=head))
            if viewer in marked:
                watch.observe(dict(battle=1, seat=viewer, kind="state",
                                   detail=dict(deviations=[3], settling=not recovered, liveLoss=5)))
        errors = []
        watch.validate(lambda kind, *args: errors.append(kind), completed)
        return errors

    def test_guest_click_does_not_override_host(self):
        self.assertEqual(self.reports(), [])
        self.assertEqual(self.reports(marked=(0,)), ["missing-deviation"])
        self.assertEqual(self.reports(recovered=False), ["missing-recovery"])
        self.assertEqual(self.reports(host=True), ["false-deviation"])

    def test_changed_target_copy_or_choice_needs_investigation(self):
        for change in (dict(target=5), dict(CardStateDigest="other"), dict(picks=[["DEFEND"]])):
            self.assertEqual(self.reports(**change), ["unexpected-action"])

    def test_interrupted_batch_checks_finished_battles(self):
        self.assertEqual(self.reports(marked=(), completed={1}), ["missing-deviation"])
        self.assertEqual(self.reports(marked=(), completed={2}), [])

    def test_queued_card_keeps_order_and_menu_boundaries(self):
        shown = [["A", "B"], ["C"]]
        self.assertEqual(self.reports(picks=shown, actual_picks=shown), [])
        for picks in ([["B", "A"], ["C"]], [["A"], ["B", "C"]], [["A", "B"]]):
            self.assertEqual(self.reports(picks=shown, actual_picks=picks), ["unexpected-action"])
