using System;
using System.Collections.Generic;

namespace GRRP
{
    // Sorted and merged only when consumed. Adjacent writes during a batch coalesce immediately.
    sealed class DirtyRanges
    {
        readonly List<(int start, int end)> m_Ranges = new();

        public int Count => m_Ranges.Count;
        public (int start, int end) this[int index] => m_Ranges[index];

        public void Add(int start, int count)
        {
            if (count <= 0)
                return;
            int end = start + count;
            int last = m_Ranges.Count - 1;
            if (last >= 0)
            {
                var range = m_Ranges[last];
                if (start >= range.start && start <= range.end)
                {
                    m_Ranges[last] = (range.start, Math.Max(range.end, end));
                    return;
                }
            }
            m_Ranges.Add((start, end));
        }

        public void Merge()
        {
            if (m_Ranges.Count < 2)
                return;
            m_Ranges.Sort((a, b) => a.start.CompareTo(b.start));
            int write = 0;
            for (int read = 1; read < m_Ranges.Count; read++)
            {
                var range = m_Ranges[write];
                var next = m_Ranges[read];
                if (next.start <= range.end)
                    m_Ranges[write] = (range.start, Math.Max(range.end, next.end));
                else
                    m_Ranges[++write] = next;
            }
            m_Ranges.RemoveRange(write + 1, m_Ranges.Count - write - 1);
        }

        public void Clear() => m_Ranges.Clear();
    }
}
