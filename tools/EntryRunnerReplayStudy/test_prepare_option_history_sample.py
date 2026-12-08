import unittest
import numpy as np
from prepare_option_history_sample import first_actionable_reference


class KnownReferenceIntegrity(unittest.TestCase):
    def test_first_signal_uses_only_its_completed_close(self):
        bars=np.array([[0,100,102,98,101],[60,101,104,100,103],[120,103,150,102,149]],float)
        self.assertEqual(first_actionable_reference(bars,np.array([120,180])),(103,120))
        bars[-1,1:]=9999
        self.assertEqual(first_actionable_reference(bars,np.array([120,180])),(103,120))

    def test_no_signal_does_not_invent_an_actionable_price(self):
        self.assertIsNone(first_actionable_reference(np.zeros((1,5)),np.array([])))

    def test_a_missing_reference_clock_is_not_silently_shifted(self):
        with self.assertRaises(ValueError):first_actionable_reference(np.array([[0,100,102,98,101]]),np.array([120]))


if __name__=='__main__':unittest.main()
