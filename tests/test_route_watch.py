import sys
import unittest
from pathlib import Path
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts"))
from route_watch import RouteWatch, MidRoundWatch

class WatchTest(unittest.TestCase):
    def setUp(self):
        self.watch = RouteWatch()
        self.sample(0)

    def sample(self, now, battle=1, **kw):
        d=dict(live=True, idle=True, board="a", plan="胜", liveOutcome="胜",
               liveLoss=0, openingOutcome="胜", openingLoss=0)
        d.update(kw)
        return [(hard,key) for hard,key,_ in self.watch.receive(
            dict(battle=battle,kind="state",detail=d),now)]

    def test_recovery(self):
        self.assertEqual(self.sample(1,liveLoss=30),[(False,"unmarked-loss-increase")])
        self.assertEqual(self.sample(2),[])
        self.assertEqual(self.sample(5),[])

    def test_stable(self):
        for args, issue in [(dict(liveLoss=3),"unmarked-loss-increase"),
                (dict(liveOutcome="败"),"unmarked-win-to-loss"),
                (dict(plan=None),"live-route-missing"),
                (dict(openingLoss=2),"opening-higher-loss")]:
            self.setUp()
            self.assertEqual(self.sample(1,board="b",**args),[(False,issue)])
            self.assertEqual(self.sample(4,board="b",**args),[(True,issue)])
            self.assertEqual(self.sample(8,board="b",**args),[])

    def test_ignore(self):
        for kw in [dict(hidden=True),dict(settling=True),dict(idle=False),
                   dict(liveGoal="new"),dict(diverged=True),dict(battle=2)]:
            self.setUp()
            self.assertEqual(self.sample(1,liveLoss=30,**kw),[])
        list(self.watch.receive(dict(kind="action",battle=2,detail=dict(detail=dict(followed=False))),2))
        self.assertEqual(self.sample(3,battle=2,liveLoss=40),[])


class ActionWatchTest(unittest.TestCase):
    def setUp(self):
        self.watch = MidRoundWatch()
        self.state()

    def state(self, **updates):
        d = dict(live=True, idle=True, board="before", round=2, liveLoss=14, liveOutcome="\u80dc")
        d.update(updates)
        return self.watch.receive(dict(battle=1, time="t", kind="state", detail=d))

    def play(self, kind, followed=True):
        action = dict(actionId=521, followed=followed, actual=dict(Kind=kind))
        self.watch.receive(dict(kind="action", detail=dict(detail=action)))

    def test_reflected_damage_between_rounds(self):
        self.play("end")
        self.assertIsNone(self.state())
        self.assertIsNone(self.state(round=3, settling=True))
        spike = self.state(round=3, board="after", liveLoss=22)
        self.assertEqual((spike["before"], spike["after"], spike["actions"]), (14, 22, [521]))
        self.assertEqual((self.watch.checked, self.watch.end_checks), (0, 1))
        self.assertIsNone(self.state(round=3, board="after", liveLoss=22))

    def test_ignore_unrelated_results(self):
        for options in [dict(round=4), dict(liveGoal="other"), dict(diverged=True)]:
            self.setUp()
            self.play("end")
            self.assertIsNone(self.state(board="after", liveLoss=22, **options))
            self.assertEqual(self.watch.end_checks, 0)

    def test_separate_inputs(self):
        self.play("end", followed=False)
        self.assertIsNone(self.state(board="next", round=3, liveLoss=22))
        self.play("card")
        self.assertFalse(self.state(board="new", round=3, liveLoss=23)["includesEnd"])
        self.assertEqual((self.watch.checked, self.watch.end_checks), (1, 0))

if __name__ == "__main__":
    unittest.main()
