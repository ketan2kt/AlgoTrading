import unittest
from trade_interval_comparison import overlapping_intervals


class IntervalAccounting(unittest.TestCase):
    def trade(self,start,end,pnl):
        return dict(contract='CE',side=1,entryAt=start,exitAt=end,referenceNetPnl=pnl)

    def test_one_runner_is_not_counted_repeatedly_against_old_winners(self):
        groups=overlapping_intervals([self.trade(1,3,10),self.trade(4,6,20)],[self.trade(0,7,35)])
        self.assertEqual(len(groups),1)
        self.assertEqual(groups[0]['referenceWinningCash'],30)
        self.assertEqual(groups[0]['candidateWinningCash'],35)
        self.assertEqual(groups[0]['winnerCashShortfall'],0)

    def test_avoided_loser_cannot_hide_a_cut_winner_in_the_same_interval(self):
        groups=overlapping_intervals([self.trade(1,3,10),self.trade(4,6,-9)],[self.trade(0,7,1)])
        self.assertEqual(groups[0]['referenceNetPnl'],groups[0]['candidateNetPnl'])
        self.assertEqual(groups[0]['winnerCashShortfall'],9)

    def test_disconnected_winning_moves_remain_unmatched(self):
        groups=overlapping_intervals([self.trade(1,3,10)],[self.trade(4,6,20)])
        self.assertEqual(len(groups),2)
        self.assertEqual(sum(g['winnerCashShortfall'] for g in groups),10)

    def test_opposite_direction_does_not_claim_to_preserve_the_same_move(self):
        other=self.trade(0,4,20);other['side']=-1
        groups=overlapping_intervals([self.trade(1,3,10)],[other])
        self.assertEqual(len(groups),2)


if __name__=='__main__':unittest.main()
