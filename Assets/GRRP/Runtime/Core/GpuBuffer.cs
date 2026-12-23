using System;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    public sealed class GpuBuffer : IDisposable
    {
        readonly string m_Name;
        readonly GraphicsBuffer.Target m_Target;
        readonly int m_Stride;
        GraphicsBuffer m_Buffer;
        IntPtr m_NativePointer;

        public GpuBuffer(string name, GraphicsBuffer.Target target, int stride, int initialCount = 64)
        {
            m_Name = name;
            m_Target = target;
            m_Stride = stride;
            Allocate(Math.Max(1, initialCount));
        }

        public GraphicsBuffer Buffer => m_Buffer;
        public int Count => m_Buffer.count;
        public int Stride => m_Stride;
        public int Version { get; private set; }

        public IntPtr NativePointer
        {
            get
            {
                if (m_NativePointer == IntPtr.Zero && m_Buffer != null)
                    m_NativePointer = m_Buffer.GetNativeBufferPtr();
                return m_NativePointer;
            }
        }

        public bool EnsureCapacity(int count)
        {
            if (count <= m_Buffer.count)
                return false;
            int capacity = m_Buffer.count;
            while (capacity < count)
                capacity = capacity < (1 << 20) ? capacity * 2 : capacity + (1 << 20);
            Allocate(capacity);
            return true;
        }

        public void Resize(int count)
        {
            if (count != m_Buffer.count)
                Allocate(Math.Max(1, count));
        }

        void Allocate(int count)
        {
            m_Buffer?.Release();
            m_Buffer = new GraphicsBuffer(m_Target, count, m_Stride) { name = m_Name };
            m_NativePointer = IntPtr.Zero;
            Version++;
        }

        public void Upload<T>(CommandBuffer cmd, NativeArray<T> data, int sourceStart, int destinationStart, int count) where T : struct
        {
            if (count <= 0)
                return;
            cmd.SetBufferData(m_Buffer, data, sourceStart, destinationStart, count);
        }

        public void Dispose()
        {
            m_Buffer?.Release();
            m_Buffer = null;
            m_NativePointer = IntPtr.Zero;
        }

        public static implicit operator GraphicsBuffer(GpuBuffer buffer) => buffer?.m_Buffer;
    }
}
