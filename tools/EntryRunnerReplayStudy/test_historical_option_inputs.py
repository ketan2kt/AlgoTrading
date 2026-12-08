import unittest
import math
from historical_option_inputs import normalize,timestamp,INDIA,option_costs,read_samples
import datetime as dt
import tempfile
import json
from pathlib import Path


class HistoricalOptionInputs(unittest.TestCase):
    def record(self):
        return dict(market='nifty',date='2022-12-01',contract='NSE-NIFTY-08Dec22-18800-CE',expiry='2022-12-08',
            history=dict(candles=[dict(sourceTimestamp='2022-12-01T09:15:00',open=100,high=105,low=95,close=102,volume=None,openInterest=None)]))

    def test_provider_naive_indian_time_is_not_interpreted_as_utc(self):
        self.assertEqual(timestamp('2022-12-01T09:15:00'),timestamp('2022-12-01T03:45:00Z'))

    def test_absent_volume_and_oi_remain_unknown(self):
        bars=normalize(self.record())['bars']
        self.assertTrue(math.isnan(bars[0,5]));self.assertTrue(math.isnan(bars[0,6]))

    def test_provider_empty_unsupported_series_is_not_synthetic_zero_profit(self):
        r=self.record();r['history']=dict(typedParserRejected=True,rawPayload=dict(candles=[]))
        self.assertIsNone(normalize(r))

    def test_official_close_point_is_not_a_regular_trading_minute(self):
        r=self.record();r['history']['candles'][0]['sourceTimestamp']='2022-12-01T15:30:00'
        out=normalize(r);self.assertEqual(len(out['bars']),0);self.assertEqual(out['excludedOutOfSession'],1)

    def test_conflicting_prices_are_not_silently_overwritten(self):
        r=self.record();other=dict(r['history']['candles'][0]);other['close']=103;r['history']['candles'].append(other)
        with self.assertRaises(ValueError):normalize(r)

    def test_conflicted_contract_is_quarantined_without_discarding_other_markets(self):
        bad=self.record();other=dict(bad['history']['candles'][0]);other['close']=103;bad['history']['candles'].append(other)
        good=self.record();good.update(market='bank-nifty',contract='NSE-BANKNIFTY-08Dec22-18800-CE')
        with tempfile.TemporaryDirectory() as temp:
            root=Path(temp);(root/'attempt-0001.done').write_text('0')
            (root/'result-0001.json').write_text(json.dumps(dict(results=[bad,good])))
            pairs,receipt=read_samples([root])
            self.assertIn(('nifty','2022-12-01'),pairs)
            self.assertEqual(len(pairs[('nifty','2022-12-01')]['CE']['bars']),0)
            self.assertIn(('bank-nifty','2022-12-01'),pairs)
            self.assertEqual(len(receipt['unavailable']),1)

    def test_quarantine_keeps_other_minutes_and_cannot_restore_a_conflict(self):
        r=self.record();first=dict(r['history']['candles'][0]);conflict=dict(first);conflict['close']=103
        later=dict(first);later['sourceTimestamp']='2022-12-01T09:16:00'
        r['history']['candles']=[first,conflict,first,later]
        item=normalize(r,quarantine_conflicts=True)
        self.assertEqual(len(item['bars']),1);self.assertEqual(len(item['conflictedMinutes']),1)
        self.assertEqual(item['bars'][0,0],timestamp(later['sourceTimestamp']))

    def test_misrouted_market_or_contract_expiry_is_rejected(self):
        r=self.record();r['market']='bank-nifty'
        with self.assertRaises(ValueError):normalize(r)
        r=self.record();r['expiry']='2022-12-15'
        with self.assertRaises(ValueError):normalize(r)

    def test_untraded_zero_price_is_missing_not_a_free_entry(self):
        r=self.record();r['history']['candles'][0].update(open=0,high=0,low=0,close=0)
        out=normalize(r);self.assertEqual(len(out['bars']),0);self.assertEqual(out['unusablePriceRows'],1)

    def test_fee_arithmetic_matches_current_nse_bse_application_schedule(self):
        self.assertEqual(str(option_costs([(True,100,100),(False,110,100)])),'72.83')
        self.assertEqual(str(option_costs([(True,100,100),(False,110,100)],'BSE')),'72.20')

    def test_partial_is_an_additional_executed_order_not_a_duplicate_entry(self):
        # 96.0450272 before total rounding; do not sum rounded components.
        self.assertEqual(str(option_costs([(True,100,100),(False,105,40),(False,110,60)])),'96.05')


if __name__=='__main__':unittest.main()
