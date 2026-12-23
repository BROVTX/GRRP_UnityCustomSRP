using System.Collections.Generic;

namespace GRRP
{
    // Consumers read changes without owning the journal. A lagging consumer can resynchronize.
    sealed class ChangeJournal<T>
    {
        readonly T[] m_Entries;
        long m_FirstAvailableVersion;

        public ChangeJournal(int capacity) => m_Entries = new T[capacity];

        public long Version { get; private set; }

        public void Add(T change)
        {
            m_Entries[(int)(Version % m_Entries.Length)] = change;
            Version++;
        }

        public bool Collect(long since, List<T> output, int limit = int.MaxValue)
        {
            long count = Version - since;
            if (since < m_FirstAvailableVersion || count < 0 || count > m_Entries.Length || count > limit)
                return false;
            for (long i = since; i < Version; i++)
                output.Add(m_Entries[(int)(i % m_Entries.Length)]);
            return true;
        }

        // A marker without a local change makes lagging consumers rebuild their cached state.
        public void Invalidate() => m_FirstAvailableVersion = ++Version;
    }
}
