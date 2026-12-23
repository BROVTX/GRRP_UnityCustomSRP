using System.Collections.Generic;

namespace GRRP
{
    sealed class RangeAllocator
    {
        readonly List<(int start, int count)> m_Free = new List<(int, int)>();

        public int Capacity { get; private set; }
        public int Used { get; private set; }

        public void Clear()
        {
            m_Free.Clear();
            Capacity = 0;
            Used = 0;
        }

        public int Allocate(int count)
        {
            if (count <= 0)
                return 0;
            for (int i = 0; i < m_Free.Count; i++)
            {
                var range = m_Free[i];
                if (range.count < count)
                    continue;
                if (range.count == count)
                    m_Free.RemoveAt(i);
                else
                    m_Free[i] = (range.start + count, range.count - count);
                Used += count;
                return range.start;
            }
            int start = Capacity;
            Capacity += count;
            Used += count;
            return start;
        }

        public void Free(int start, int count)
        {
            if (count <= 0)
                return;
            Used -= count;
            int index = 0;
            while (index < m_Free.Count && m_Free[index].start < start)
                index++;
            m_Free.Insert(index, (start, count));
            if (index + 1 < m_Free.Count && m_Free[index].start + m_Free[index].count == m_Free[index + 1].start)
            {
                m_Free[index] = (m_Free[index].start, m_Free[index].count + m_Free[index + 1].count);
                m_Free.RemoveAt(index + 1);
            }
            if (index > 0 && m_Free[index - 1].start + m_Free[index - 1].count == m_Free[index].start)
            {
                m_Free[index - 1] = (m_Free[index - 1].start, m_Free[index - 1].count + m_Free[index].count);
                m_Free.RemoveAt(index);
            }
            if (m_Free.Count > 0)
            {
                var last = m_Free[m_Free.Count - 1];
                if (last.start + last.count == Capacity)
                {
                    Capacity = last.start;
                    m_Free.RemoveAt(m_Free.Count - 1);
                }
            }
        }
    }
}
