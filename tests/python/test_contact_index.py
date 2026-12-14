from pathlib import Path
import sys
import unittest
sys.path.insert(0, str(Path(__file__).resolve().parents[2] / 'worker'))
from contact_index import ContactIndex

class ContactIndexTests(unittest.TestCase):
    def test_substring_unicode_literal_symbols_and_recency(self):
        index = ContactIndex([
            ('p1', 'Bristol', '', '', None, 1),
            ('p2', 'bristol', '超级答题', '', None, 9),
            ('p3', 'contains %_', '', '', None, 3),
        ])
        self.assertEqual(['p2', 'p1'], [p['id'] for p in index.search('BRIS')])
        self.assertEqual(['p2'], [p['id'] for p in index.search('级答')])
        self.assertEqual(['p3'], [p['id'] for p in index.search('%_')])
        self.assertEqual([], index.search('risbris'))

    def test_ngram_candidates_are_rechecked_and_limits_apply(self):
        index = ContactIndex([('a', 'abXbc', '', '', None, 0), ('b', 'abc', '', '', None, 0)])
        self.assertEqual(['b'], [p['id'] for p in index.search('abc')])
        self.assertEqual(1, len(index.search('', 1)))

    def test_a_malformed_row_is_skipped_not_fatal(self):
        # A schema variant that projects fewer columns used to lose the whole list.
        index = ContactIndex([('p1', 'one', '', '', None, 1), ('p2', 'two'), None,
                              (['unhashable'], 'three', '', '', None, 0), ('p4', 'four', '', '', None, 4)])
        # Newest first: the order the user sees.
        self.assertEqual(['p4', 'p1'], [p['id'] for p in index.search('')])
        self.assertEqual(['p4'], [p['id'] for p in index.search('four')])

    def test_a_set_failure_on_every_row_degrades_instead_of_dying(self):
        # The 2026-12-14 14:35 signature: `set()` itself failing mid-build
        # ('set_iterator' object is not callable at the setdefault line).
        # No row value can produce that through _text, so reproduce the
        # runtime failure directly: every row must survive as an entry
        # (the empty search still lists it) instead of losing the list.
        import builtins
        from unittest import mock
        real_set = builtins.set

        def failing_set(*args, **kwargs):
            if not args and not kwargs:
                raise TypeError("'set_iterator' object is not callable")
            return real_set(*args, **kwargs)

        rows = [('p1', 'one', '', '', None, 1), ('p2', 'two', '', '', None, 2)]
        with mock.patch.object(builtins, "set", failing_set):
            index = ContactIndex(rows)
        self.assertEqual(2, len(index.entries))
        self.assertEqual(['p2', 'p1'], [entry['id'] for entry in index.search('')])
        self.assertEqual([], index.search('one'))  # keyword search degraded, not fatal

    def test_an_unhashable_display_value_is_text(self):
        # The same shape as the old crash: a display value that is not a string.
        index = ContactIndex([('p1', {'nick': 'x'}, '', '', None, 0)])
        self.assertEqual(['p1'], [p['id'] for p in index.search('p1')])
        self.assertEqual('<dict>', index.entries[0][0]['name'])

if __name__ == '__main__':
    unittest.main()
