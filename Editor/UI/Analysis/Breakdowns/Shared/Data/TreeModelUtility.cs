using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using UnityEngine.UIElements;

namespace Unity.MemoryProfiler.Editor.UI
{
    static class TreeModelUtility
    {
        internal const int CancellableSortMinCount = 1024;
        const int k_ComparisonsPerCancellationCheck = 1024;

        public static void SortCancellable<T>(List<T> list, Comparison<T> comparison, CancellationToken cancellationToken)
        {
            if (!cancellationToken.CanBeCanceled || list.Count < CancellableSortMinCount)
            {
                list.Sort(comparison);
                return;
            }

            var comparisons = 0;
            try
            {
                list.Sort((x, y) =>
                {
                    if (++comparisons % k_ComparisonsPerCancellationCheck == 0)
                        cancellationToken.ThrowIfCancellationRequested();
                    return comparison(x, y);
                });
            }
            // List.Sort wraps exceptions thrown by the comparison.
            catch (InvalidOperationException e) when (e.InnerException is OperationCanceledException canceled)
            {
                ExceptionDispatchInfo.Capture(canceled).Throw();
            }
        }

        public sealed class KeySortBuffer<T, TKey>
        {
            internal T[] Items = Array.Empty<T>();
            internal TKey[] Keys = Array.Empty<TKey>();

            internal void EnsureCapacity(int count)
            {
                if (Items.Length >= count)
                    return;
                var capacity = Math.Max(count, Items.Length * 2);
                Items = new T[capacity];
                Keys = new TKey[capacity];
            }
        }

        public static void SortByKeyCancellable<T, TKey>(List<T> list, Func<T, TKey> getKey, IComparer<TKey> keyComparer, CancellationToken cancellationToken, KeySortBuffer<T, TKey> buffer = null)
        {
            var count = list.Count;
            if (count < 2)
                return;

            var pollCancellation = cancellationToken.CanBeCanceled && count >= CancellableSortMinCount;
            buffer ??= new KeySortBuffer<T, TKey>();
            buffer.EnsureCapacity(count);
            var items = buffer.Items;
            var keys = buffer.Keys;
            for (var i = 0; i < count; i++)
            {
                if (pollCancellation && i % k_ComparisonsPerCancellationCheck == 0)
                    cancellationToken.ThrowIfCancellationRequested();
                var item = list[i];
                items[i] = item;
                keys[i] = getKey(item);
            }

            keyComparer ??= Comparer<TKey>.Default;
            if (pollCancellation)
                keyComparer = new CancellableComparer<TKey>(keyComparer, cancellationToken);

            try
            {
                Array.Sort(keys, items, 0, count, keyComparer);
            }
            // Array.Sort wraps exceptions thrown by the comparer.
            catch (InvalidOperationException e) when (e.InnerException is OperationCanceledException canceled)
            {
                ExceptionDispatchInfo.Capture(canceled).Throw();
            }

            for (var i = 0; i < count; i++)
            {
                if (pollCancellation && i % k_ComparisonsPerCancellationCheck == 0)
                    cancellationToken.ThrowIfCancellationRequested();
                list[i] = items[i];
            }
        }

        sealed class CancellableComparer<TKey> : IComparer<TKey>
        {
            readonly IComparer<TKey> m_Inner;
            readonly CancellationToken m_CancellationToken;
            int m_Comparisons;

            public CancellableComparer(IComparer<TKey> inner, CancellationToken cancellationToken)
            {
                m_Inner = inner;
                m_CancellationToken = cancellationToken;
            }

            public int Compare(TKey x, TKey y)
            {
                if (++m_Comparisons % k_ComparisonsPerCancellationCheck == 0)
                    m_CancellationToken.ThrowIfCancellationRequested();
                return m_Inner.Compare(x, y);
            }
        }

        public static List<TreeViewItemData<T>> RetrieveLeafNodesOfTree<T>(List<TreeViewItemData<T>> rootItems)
        {
            var items = new List<TreeViewItemData<T>>();

            // Depth-first search to retrieve leaves.
            var stack = new Stack<TreeViewItemData<T>>(rootItems);
            while (stack.Count > 0)
            {
                var node = stack.Pop();
                if (node.hasChildren)
                {
                    foreach (var child in node.children)
                        stack.Push(child);
                }
                else
                {
                    items.Add(node);
                }
            }

            return items;
        }
    }
}
