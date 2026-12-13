import unittest

from mutation_diff import spans


class SpansTests(unittest.TestCase):
    def test_maps_each_added_line_range_to_its_utf16_span(self):
        text = "a\r\nbé\n𝄞c\nd\n"
        patch = "@@ -1,0 +2,2 @@\n+bé\n+𝄞c\n@@ -4 +4 @@\n-x\n+d\n"
        self.assertEqual(spans(text, patch), [(3, 10), (10, 12)])

    def test_skips_a_pure_deletion(self):
        self.assertEqual(spans("a\nb\n", "@@ -2,1 +1,0 @@\n-x\n"), [])


if __name__ == "__main__":
    unittest.main()
