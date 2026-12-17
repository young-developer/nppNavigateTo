using System;
using System.Collections.Generic;
using NppPluginNET;

namespace NavigateTo.Tests
{
    public class CloseTargetResolverTester
    {
        public static void Test()
        {
            int ii = 0;
            int failed = 0;

            var tabA = new OpenTabInfo { Path = @"C:\src\a.txt", BufferId = new IntPtr(0x111), View = 0, Index = 0 };
            var tabB = new OpenTabInfo { Path = @"C:\src\b.cs", BufferId = new IntPtr(0x222), View = 1, Index = 2 };
            var untitled1 = new OpenTabInfo { Path = "new 1", BufferId = new IntPtr(0x333), View = 0, Index = 1 };
            var untitled2 = new OpenTabInfo { Path = "new 2", BufferId = new IntPtr(0x444), View = 0, Index = 2 };
            var map = new Dictionary<string, List<OpenTabInfo>>(StringComparer.OrdinalIgnoreCase)
            {
                [@"C:\src\a.txt"] = new List<OpenTabInfo> { tabA },
                [@"C:\src\b.cs"] = new List<OpenTabInfo> { tabB },
                ["new 1"] = new List<OpenTabInfo> { untitled1 },
                ["new 2"] = new List<OpenTabInfo> { untitled2 },
            };

            OpenTabInfo Row(string path, int view, int index)
            {
                return new OpenTabInfo { Path = path, View = view, Index = index };
            }

            var testcases = new (string description, OpenTabInfo[] selectedRows, OpenTabInfo[] expectedTargets)[]
            {
                ("stale row for a file closed after the grid was built is skipped",
                    new[] { Row(@"C:\gone\closed.txt", -1, -1) }, new OpenTabInfo[0]),
                ("empty path row is skipped",
                    new[] { Row("", -1, -1) }, new OpenTabInfo[0]),
                ("null path row is skipped",
                    new[] { Row(null, -1, -1) }, new OpenTabInfo[0]),
                ("exact path match resolves to the live buffer id, view and index",
                    new[] { Row(@"C:\src\b.cs", -1, -1) }, new[] { tabB }),
                ("path comparison ignores case",
                    new[] { Row(@"c:\SRC\A.TXT", -1, -1) }, new[] { tabA }),
                ("multiple selections resolve in selection order",
                    new[] { Row(@"C:\src\b.cs", -1, -1), Row(@"C:\src\a.txt", -1, -1) }, new[] { tabB, tabA }),
                ("mixed stale and live rows resolve only the live ones",
                    new[] { Row(@"C:\gone\closed.txt", -1, -1), Row(@"C:\src\a.txt", -1, -1), Row("", -1, -1) },
                    new[] { tabA }),
                ("untitled tab resolves by its live 'new N' label",
                    new[] { Row("new 1", 0, 1) }, new[] { untitled1 }),
                ("untitled row whose tab was closed meanwhile is skipped",
                    new[] { Row("new 9", 0, 9) }, new OpenTabInfo[0]),
                ("untitled row with stale view/position still resolves while its name is unique",
                    new[] { Row("new 2", 1, 37) }, new[] { untitled2 }),
                ("mixed untitled and real file selection resolves both in order",
                    new[] { Row("new 1", 0, 1), Row(@"C:\src\a.txt", 0, 0) }, new[] { untitled1, tabA }),
            };

            foreach ((string description, OpenTabInfo[] selectedRows, OpenTabInfo[] expectedTargets) in testcases)
            {
                ii++;
                List<OpenTabInfo> resolved = CloseTargetResolver.Resolve(selectedRows, map);
                bool ok = resolved.Count == expectedTargets.Length;
                for (int i = 0; ok && i < expectedTargets.Length; i++)
                {
                    ok = resolved[i].BufferId == expectedTargets[i].BufferId &&
                         resolved[i].View == expectedTargets[i].View &&
                         resolved[i].Index == expectedTargets[i].Index;
                }
                if (!ok)
                {
                    failed++;
                    MiscUtils.AddLine($"Close target resolution failed: {description}");
                }
            }

            // the same name can be live twice (file cloned into both views, or a
            // colliding untitled label): row view/position picks the entry, and a
            // row that cannot pin one down is skipped instead of guessed
            var untitledDupV0 = new OpenTabInfo { Path = "new 1", BufferId = new IntPtr(0x555), View = 0, Index = 0 };
            var untitledDupV1 = new OpenTabInfo { Path = "new 1", BufferId = new IntPtr(0x666), View = 1, Index = 3 };
            var dupMap = new Dictionary<string, List<OpenTabInfo>>(StringComparer.OrdinalIgnoreCase)
            {
                ["new 1"] = new List<OpenTabInfo> { untitledDupV0, untitledDupV1 },
            };

            var dupTestcases = new (string description, OpenTabInfo selectedRow, OpenTabInfo[] expectedTargets)[]
            {
                ("duplicate live name resolves when row view and position match one entry",
                    Row("new 1", 1, 3), new[] { untitledDupV1 }),
                ("duplicate live name resolves for the other entry when row points there",
                    Row("new 1", 0, 0), new[] { untitledDupV0 }),
                ("duplicate live name without row view/position is skipped",
                    Row("new 1", -1, -1), new OpenTabInfo[0]),
                ("duplicate live name with stale row position is skipped",
                    Row("new 1", 1, 42), new OpenTabInfo[0]),
            };

            foreach ((string description, OpenTabInfo selectedRow, OpenTabInfo[] expectedTargets) in dupTestcases)
            {
                ii++;
                List<OpenTabInfo> resolved = CloseTargetResolver.Resolve(new[] { selectedRow }, dupMap);
                bool ok = resolved.Count == expectedTargets.Length;
                for (int i = 0; ok && i < expectedTargets.Length; i++)
                {
                    ok = resolved[i].BufferId == expectedTargets[i].BufferId &&
                         resolved[i].View == expectedTargets[i].View &&
                         resolved[i].Index == expectedTargets[i].Index;
                }
                if (!ok)
                {
                    failed++;
                    MiscUtils.AddLine($"Close target resolution failed: {description}");
                }
            }

            // buffer IDs are recycled pointers: identity must come from the fresh
            // map entry keyed by name, not from any pointer the grid remembers
            ii++;
            var mapReused = new Dictionary<string, List<OpenTabInfo>>(StringComparer.OrdinalIgnoreCase)
            {
                [@"C:\src\a.txt"] = new List<OpenTabInfo>
                {
                    new OpenTabInfo
                    {
                        Path = @"C:\src\a.txt", BufferId = new IntPtr(0x777), View = 1, Index = 1
                    },
                },
            };
            List<OpenTabInfo> reused = CloseTargetResolver.Resolve(
                new[] { Row(@"C:\src\a.txt", 0, 0) }, mapReused);
            if (reused.Count != 1 || reused[0].BufferId != new IntPtr(0x777) ||
                reused[0].View != 1 || reused[0].Index != 1)
            {
                failed++;
                MiscUtils.AddLine("Close target resolution failed: buffer-ID reuse resolves to fresh map entry");
            }

            MiscUtils.AddLine($"Ran {ii} tests and failed {failed}");
        }
    }
}
