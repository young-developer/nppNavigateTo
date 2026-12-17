using System;
using System.Collections.Generic;

namespace NppPluginNET
{
    /// A tab currently open in Notepad++, captured from it right before an action.
    /// For unsaved documents Path carries the label Notepad++ returns in the file
    /// path's place (the localized "new N"), which is a valid tab identity even
    /// though it is not a path.
    public struct OpenTabInfo
    {
        public string Path;
        public IntPtr BufferId;
        public int View;
        public int Index;
    }

    public static class CloseTargetResolver
    {
        /// Maps grid-selected tab rows onto tabs that are still open, dropping
        /// rows that must not be closed. Rows carry only their displayed identity
        /// plus the grid's last-known View/Index; those coordinates only
        /// disambiguate same-name entries and are otherwise ignored (tab indexes
        /// shift as documents close, the live snapshot supplies current positions).
        public static List<OpenTabInfo> Resolve(IEnumerable<OpenTabInfo> selectedRows,
            IDictionary<string, List<OpenTabInfo>> openTabsByName)
        {
            var targets = new List<OpenTabInfo>();
            if (selectedRows == null || openTabsByName == null)
                return targets;
            foreach (OpenTabInfo row in selectedRows)
            {
                if (string.IsNullOrEmpty(row.Path))
                    continue;
                List<OpenTabInfo> live;
                if (!openTabsByName.TryGetValue(row.Path, out live) || live.Count == 0)
                    continue;
                if (live.Count == 1)
                {
                    targets.Add(live[0]);
                    continue;
                }
                OpenTabInfo match = default(OpenTabInfo);
                bool found = false;
                foreach (OpenTabInfo candidate in live)
                {
                    if (candidate.View != row.View || candidate.Index != row.Index)
                        continue;
                    if (found)
                    {
                        found = false;
                        break;
                    }
                    match = candidate;
                    found = true;
                }
                if (found)
                    targets.Add(match);
            }
            return targets;
        }
    }
}
