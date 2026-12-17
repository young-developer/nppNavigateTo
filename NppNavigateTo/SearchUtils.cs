using System;
using System.Collections.Generic;
using System.Linq;

namespace NppPluginNET
{
    public static class SearchUtils
    {
        public static List<FileModel> FuzzySearchFilePath(
            string filter,
            List<FileModel> fileList,
            int tolerance)
        {
            string lowerFilter = filter.ToLower();
            List<FileModel> foundFiles =
            (
                from s in fileList
                let lcs = s.FilePath.ToLower().LcsLength(lowerFilter)
                where lcs >= filter.Length - tolerance
                orderby lcs descending
                select s
            ).ToList();

            return foundFiles;
        }

        public static List<FileModel> FuzzySearchFileName(
            string filter,
            List<FileModel> fileList,
            int tolerance)
        {
            string lowerFilter = filter.ToLower();
            List<FileModel> foundFiles =
            (
                from s in fileList
                let lcs = s.FileName.ToLower().LcsLength(lowerFilter)
                where lcs >= filter.Length - tolerance
                orderby lcs descending
                select s
            ).ToList();

            return foundFiles;
        }

        public static List<FileModel> FuzzySearchFilenamePreferred(
            string filter,
            List<FileModel> fileList,
            int tolerance)
        {
            string lowerFilter = filter.ToLower();
            int threshold = filter.Length - tolerance;
            var scored = new List<(FileModel fm, int nameLCS, int pathLCS)>(fileList.Count);
            foreach (FileModel s in fileList)
            {
                int nameLCS = s.FileName.ToLower().LcsLength(lowerFilter);
                int pathLCS = s.FilePath.ToLower().LcsLength(lowerFilter);
                if (nameLCS >= threshold || pathLCS >= threshold)
                    scored.Add((s, nameLCS, pathLCS));
            }

            List<FileModel> foundFiles = scored
                .Where(t => t.nameLCS >= threshold)
                .OrderByDescending(t => t.nameLCS)
                .Select(t => t.fm)
                .ToList();

            var existingPaths = new HashSet<string>(foundFiles.Select(f => f.FilePath), StringComparer.OrdinalIgnoreCase);
            foreach (var t in scored.Where(t => t.pathLCS >= threshold).OrderByDescending(t => t.pathLCS))
            {
                if (existingPaths.Add(t.fm.FilePath))
                {
                    foundFiles.Add(t.fm);
                }
            }
            return foundFiles;
        }

        public static List<FileModel> FuzzySearch(string filter, List<FileModel> fileList, int tolerance)
        {
            string lowerFilter = filter.ToLower();
            List<FileModel> foundFiles =
            (
                from s in fileList
                let nameLCS = s.FileName.ToLower().LcsLength(lowerFilter)
                let pathLCS = s.FilePath.ToLower().LcsLength(lowerFilter)
                let subsequenceTolerated = nameLCS >= filter.Length - tolerance ||
                                           pathLCS >= filter.Length - tolerance
                where subsequenceTolerated
                orderby nameLCS descending, pathLCS descending
                select s
            ).ToList();
            return foundFiles;
        }

        public static int LcsLength(this string a, string b)
        {
            int m = a.Length;
            int n = b.Length;
            if (m == 0 || n == 0)
                return 0;

            int[] prev = new int[n + 1];
            int[] cur = new int[n + 1];
            for (int i = 1; i <= m; i++)
            {
                for (int j = 1; j <= n; j++)
                {
                    if (a[i - 1] == b[j - 1])
                        cur[j] = prev[j - 1] + 1;
                    else
                        cur[j] = Math.Max(cur[j - 1], prev[j]);
                }
                var swap = prev;
                prev = cur;
                cur = swap;
            }
            return prev[n];
        }

        public static int[] AllIndexesOf(this string str, string substr, bool ignoreCase = false)
        {
            if (string.IsNullOrWhiteSpace(str) ||
                string.IsNullOrWhiteSpace(substr))
            {
                throw new ArgumentException("String or substring is not specified.");
            }

            var indexes = new List<int>();
            int index = 0;

            while ((index = str.IndexOf(substr, index,
                       ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) != -1)
            {
                indexes.Add(index++);
            }

            return indexes.ToArray();
        }

        #region IEnumerable_Extensions
        /// <summary>
        /// Iterates through the enumerable itbl,
        /// checking at each member to see if it is time to perform a more expensive check.<br></br>
        /// When the predicate checkIf returns true, a check is performed (e.g., a messagebox asks the user if they want to keep going)
        /// and a new checkIf and check are taken from the list of checks.<br></br>
        /// If the check returns true, stop iterating through itbl immediately.<br></br>
        /// If the check returns false, move to the next checkIf and check in the sequence of checks
        /// and keep iterating through itbl.<br></br>
        /// EXAMPLE:<br></br>
        /// * we have a sequence of numbers. There are two (checkIf, check) tuples:<br></br>
        ///     - checkIf 1 asks if a number is greater than 100. check 1 asks if the sum of a list that's being generated is greater than 100 thousand.<br></br>
        ///     - checkIf 2 asks if a number is greater than 1000. check 2 asks if the sum of the running list is greater than 1 million.<br></br>
        /// * we run this on a list that has a total sum over 1 million.
        /// The first check happens when the sum is 99 thousand, and the counting continues.
        /// The second check happens when the sum is over 1 million and the counting is halted prematurely.
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="itbl"></param>
        /// <param name="checks"></param>
        /// <returns></returns>
        public static IEnumerable<T> CheckWhen<T>(this IEnumerable<T> itbl, IEnumerable<(Func<T, bool> checkIf, Func<bool> check)> checks)
        {
            IEnumerator<(Func<T, bool>, Func<bool>)> checkIterator = checks.GetEnumerator();
            Func<bool> check = null;
            Func<T, bool> checkIf = null;
            bool noMoreChecks = false;
            try
            {
                (checkIf, check) = checkIterator.Current;
            }
            catch
            {
                noMoreChecks = true;
            }
            foreach (T t in itbl)
            {
                if (!noMoreChecks && checkIf(t))
                {
                    if (check())
                    {
                        yield break;
                    }
                    (checkIf, check) = checkIterator.MoveNext()
                        ? checkIterator.Current
                        : (null, null);
                    if (check == null)
                        noMoreChecks = true;
                }
                yield return t;
            }
        }

        /// <summary>
        /// Iterate through elements t in itbl until checkIf returns true.<br></br>
        /// When checkIf(t) is true, call check().<br></br>
        /// If check() returns true, terminate iteration.
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="itbl"></param>
        /// <param name="checkIf">condition that must be true to trigger the first check</param>
        /// <param name="check">the first check that determines whether to stop iteration</param>
        /// <returns></returns>
        public static IEnumerable<T> CheckWhen<T>(this IEnumerable<T> itbl, Func<T, bool> checkIf, Func<bool> check)
        {
            bool alreadyChecked = false;
            foreach (T t in itbl)
            {
                if (!alreadyChecked && checkIf(t))
                {
                    if (check())
                    {
                        yield break;
                    }
                    alreadyChecked = true;
                }
                yield return t;
            }
        }
    }
    #endregion
}