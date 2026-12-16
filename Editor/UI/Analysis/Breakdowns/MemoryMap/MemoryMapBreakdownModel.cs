using System;
using System.Collections.Generic;
using UnityEngine.UIElements;

namespace Unity.MemoryProfiler.Editor.UI
{
    // Data model representing the 'AllSystemMemoryBreakdown' breakdown.
    class MemoryMapBreakdownModel : TreeModel<MemoryMapBreakdownModel.ItemData>
    {
        public MemoryMapBreakdownModel(List<TreeViewItemData<ItemData>> treeRootNodes, MemorySize totalSnapshotMemorySize)
            : base(treeRootNodes)
        {
            TotalSnapshotMemorySize = totalSnapshotMemorySize;

            var totalMemorySize = new MemorySize();
            foreach (var rootItem in treeRootNodes)
                totalMemorySize += rootItem.data.TotalSize;
            TotalMemorySize = totalMemorySize;
        }

        // The total size, in bytes, of memory accounted for in the breakdown.
        public MemorySize TotalMemorySize { get; }

        // The total size, in bytes, of memory accounted for in the original snapshot.
        public MemorySize TotalSnapshotMemorySize { get; }

        /// <summary>
        /// Which kinds of memory an item and its (included) descendants contain.
        /// </summary>
        [Flags]
        public enum ContentKinds : byte
        {
            None = 0,
            Managed = 1 << 0,
            Native = 1 << 1,
        }

        // The data associated with each item in the tree.
        public readonly struct ItemData : IPrivateComparableItemData, IHasSourceIndex
        {
            const int k_ContentKindsShift = 56;
            const ulong k_ExcludedSizeMask = (1UL << k_ContentKindsShift) - 1;

            public ItemData(string name, ulong address, MemorySize size, string itemType, CachedSnapshot.SourceIndex source, ContentKinds contentKinds, ulong excludedSize = 0)
            {
                Name = name;
                Address = address;
                TotalSize = size;
                ItemType = itemType;
                Source = source;
                m_ContentKindsAndExcludedSize = ((ulong)contentKinds << k_ContentKindsShift) | (excludedSize & k_ExcludedSizeMask);
            }

            // The name of the element.
            public string Name { get; }

            // The memory address of the element.
            public ulong Address { get; }

            // The size of this item that counts towards the snapshot total.
            public MemorySize TotalSize { get; }

            // The part of this item's address range that doesn't count towards the snapshot total.
            public ulong ExcludedSize => m_ContentKindsAndExcludedSize & k_ExcludedSizeMask;

            public bool IsExcludedFromTotal => ExcludedSize > 0;

            // The size of this item's whole address range.
            public ulong SpanSize => TotalSize.Committed + ExcludedSize;

            public string ItemType { get; }

            // The index into the CachedSnapshot's data, to retrieve relevant item from CachedSnapshot.
            public CachedSnapshot.SourceIndex Source { get; }

            public ContentKinds ContentKinds => (ContentKinds)(m_ContentKindsAndExcludedSize >> k_ContentKindsShift);

            // Packed so the struct doesn't grow: every tree node is held in one Dictionary by the TreeView, whose entry array has a size cap.
            readonly ulong m_ContentKindsAndExcludedSize;
        }
    }
}
