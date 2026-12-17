using System;
using System.Collections.Generic;
using System.Linq;
using NavigateTo.Plugin.Namespace;
using NppPluginNET;

namespace NavigateTo.Tests
{
    public class FuzzyTester
    {
        public static void Test()
        {
            int ii = 0;
            int failed = 0;
            failed += TestLcsLength(ref ii);
            failed += TestFuzzyRanking(ref ii);
            failed += TestFuzzyFilenamePreferredEquivalence(ref ii);
            MiscUtils.AddLine($"Ran {ii} tests and failed {failed}");
        }

        private static List<FileModel> RankedFiles()
        {
            return new List<FileModel>
            {
                new FileModel("lpha.txt", "C:\\zz\\lpha.txt", 0, 0, "Tabs", 0),
                new FileModel("lpha.txt", "C:\\alpha\\lpha.txt", 1, 1, "Tabs", 0),
                new FileModel("zzz.cs", "C:\\alpha\\beta\\gamma.cs", 2, 2, "Tabs", 0),
                new FileModel("beta.cs", "C:\\alpha\\beta.cs", 3, 3, "Tabs", 0),
                new FileModel("alpha.cs", "C:\\src\\alpha.cs", 4, 4, "Tabs", 0),
            };
        }

        private static int TestLcsLength(ref int ii)
        {
            int failed = 0;
            var testcases = new (string a, string b, int expectedLcs)[]
            {
                ("", "abc", 0),
                ("abc", "", 0),
                ("abc", "abc", 3),
                ("aaa", "aaa", 3),
                ("aba", "baa", 2),
                ("abc", "def", 0),
                ("xabcx", "abc", 3),
                ("file", "profile", 4),
                ("readme.txt", "readme.md", 7),
                ("main.cs", "min.css", 6),
                ("abcbdab", "bdcaba", 4),
                ("subfolder/subfile.cs", "ffile.cs", 8),
                ("lpha.txt", "alpha", 4),
                ("alpx.txt", "alpha", 3),
                ("beta.cs", "alpha", 1),
                ("zzz.cs", "alpha", 0),
            };
            foreach ((string a, string b, int expectedLcs) in testcases)
            {
                ii++;
                int actual = a.LcsLength(b);
                if (actual != expectedLcs)
                {
                    failed++;
                    MiscUtils.AddLine($"LcsLength(\"{a}\", \"{b}\") EXPECTED {expectedLcs}, GOT {actual}");
                }
            }
            return failed;
        }

        private static int TestFuzzyRanking(ref int ii)
        {
            int failed = 0;
            var testcases = new (string filter, int tolerance, int[] expectedPlain, int[] expectedPreferred)[]
            {
                ("alpha", 2, new[] { 4, 1, 0, 3, 2 }, new[] { 4, 0, 1, 2, 3 }),
                ("alpha", 0, new[] { 4, 1, 3, 2 }, new[] { 4, 1, 2, 3 }),
                ("alpha", 4, new[] { 4, 1, 0, 3, 2 }, new[] { 4, 0, 1, 3, 2 }),
            };
            foreach ((string filter, int tolerance, int[] expectedPlain, int[] expectedPreferred) in testcases)
            {
                ii += 2;
                var plain = SearchUtils.FuzzySearch(filter, RankedFiles(), tolerance);
                string plainOrder = string.Join(",", plain.Select(f => f.FileIndex));
                string plainExpected = string.Join(",", expectedPlain);
                if (plainOrder != plainExpected)
                {
                    failed++;
                    MiscUtils.AddLine($"FuzzySearch(\"{filter}\", tol {tolerance}) EXPECTED [{plainExpected}], GOT [{plainOrder}]");
                }

                var preferred = SearchUtils.FuzzySearchFilenamePreferred(filter, RankedFiles(), tolerance);
                string preferredOrder = string.Join(",", preferred.Select(f => f.FileIndex));
                string preferredExpected = string.Join(",", expectedPreferred);
                if (preferredOrder != preferredExpected)
                {
                    failed++;
                    MiscUtils.AddLine($"FuzzySearchFilenamePreferred(\"{filter}\", tol {tolerance}) EXPECTED [{preferredExpected}], GOT [{preferredOrder}]");
                }
            }

            ii += 2;
            var duplicatePathFiles = new List<FileModel>
            {
                new FileModel("alpha.cs", "C:\\src\\alpha.cs", 5, 105, "Tabs", 1),
                new FileModel("alpha.cs", "C:\\src\\alpha.cs", 6, 106, "Tabs", 0),
            };
            var preferredDup = SearchUtils.FuzzySearchFilenamePreferred("alpha", duplicatePathFiles, 0);
            string dupOrder = string.Join(",", preferredDup.Select(f => f.FileIndex));
            if (dupOrder != "5,6")
            {
                failed++;
                MiscUtils.AddLine($"FuzzySearchFilenamePreferred duplicate paths EXPECTED [5,6], GOT [{dupOrder}]");
            }

            var plainDup = SearchUtils.FuzzySearch("alpha", duplicatePathFiles, 0);
            string plainDupOrder = string.Join(",", plainDup.Select(f => f.FileIndex));
            if (plainDupOrder != "5,6")
            {
                failed++;
                MiscUtils.AddLine($"FuzzySearch duplicate paths EXPECTED [5,6], GOT [{plainDupOrder}]");
            }
            return failed;
        }

        private static int TestFuzzyFilenamePreferredEquivalence(ref int ii)
        {
            int failed = 0;
            var files = RankedFiles();
            files.Add(new FileModel("alpx.cs", "C:\\alpx.cs", 7, 7, "Tabs", 0));
            files.Add(new FileModel("aalpha.cs", "C:\\x\\y\\aalpha.cs", 8, 8, "Tabs", 0));
            var queries = new (string filter, int tolerance)[]
            {
                ("alpha", 0),
                ("alpha", 2),
                ("alpha", 4),
                ("beta", 0),
                ("beta", 2),
                ("gamma", 3),
                ("srcfile", 1),
            };
            foreach ((string filter, int tolerance) in queries)
            {
                ii++;
                var expected = SearchUtils.FuzzySearchFileName(filter, files, tolerance);
                var seenPaths = new HashSet<string>(expected.Select(f => f.FilePath), StringComparer.OrdinalIgnoreCase);
                foreach (var f in SearchUtils.FuzzySearchFilePath(filter, files, tolerance))
                {
                    if (seenPaths.Add(f.FilePath))
                        expected.Add(f);
                }
                var actual = SearchUtils.FuzzySearchFilenamePreferred(filter, files, tolerance);
                if (!expected.Select(f => f.FileIndex).SequenceEqual(actual.Select(f => f.FileIndex)))
                {
                    failed++;
                    MiscUtils.AddLine(
                        $"FuzzySearchFilenamePreferred(\"{filter}\", tol {tolerance}) diverges from two-scan merge: " +
                        $"EXPECTED [{string.Join(",", expected.Select(f => f.FileIndex))}], GOT [{string.Join(",", actual.Select(f => f.FileIndex))}]");
                }
            }
            return failed;
        }
    }
}
