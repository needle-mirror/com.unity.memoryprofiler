using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using Unity.MemoryProfiler.Editor.Extensions;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.UIElements;
using static Unity.MemoryProfiler.Editor.CachedSnapshot;
using static Unity.MemoryProfiler.Editor.UI.TreeModelHelpers;

namespace Unity.MemoryProfiler.Editor.UI
{
    // Builds an AllTrackedMemoryModel.
    class AllTrackedMemoryModelBuilder
    {
        // These markers are used in Performance tests. If their usage changes, adjust the performance tests accordingly
        public const string BuildMarkerName = "AllTrackedMemoryModelBuilder.Build";
        public const string IterateHierarchyMarkerName = "AllTrackedMemoryModelBuilder.IterateHierarchy";
        public const string GenerateTreeMarkerName = "AllTrackedMemoryModelBuilder.GenerateTree";

        static readonly ProfilerMarker k_BuildMarker = new ProfilerMarker(BuildMarkerName);
        static readonly ProfilerMarker k_IterateHierarchyMarker = new ProfilerMarker(IterateHierarchyMarkerName);
        static readonly ProfilerMarker k_GenerateTreeMarker = new ProfilerMarker(GenerateTreeMarkerName);

        const string k_NativeGroupName = "Native";
        const string k_NativeObjectsGroupName = "Native Objects";
        const string k_NativeSubsystemsGroupName = "Unity Subsystems";

        /// <summary>Internal for testing purposes.</summary>
        internal const string ManagedGroupName = "Managed";
        const string k_ManagedObjectsGroupName = "Managed Objects";
        const string k_ManagedVMGroupName = "Virtual Machine";

        public const string GraphicsGroupName = SummaryTextContent.kAllMemoryCategoryGraphics;
        public const string UntrackedGroupName = "Untracked";
        const string k_UntrackedEstimatedGroupName = SummaryTextContent.kAllMemoryCategoryUntrackedEstimated;
        const string k_ExecutablesGroupName = "Executables & Mapped";
        const string k_UntrackedGraphicsName = "Graphics";

        const string k_AndroidRuntime = "Android Runtime";


        static readonly SourceIndex k_FakeInvalidlyRootedAllocationIndex = new SourceIndex(SourceIndex.SourceId.None, (long)SourceIndex.SpecialNoneCase.UnrootedAllocation);
        static readonly SourceIndex k_FakeInvalidlyLabeledAllocationIndex = new SourceIndex(SourceIndex.SourceId.None, (long)SourceIndex.SpecialNoneCase.UnknownMemLabel);
        const string k_ReservedItemName = "Reserved";

        int m_ItemId;

        public AllTrackedMemoryModelBuilder()
        {
            m_ItemId = (int)IAnalysisViewSelectable.Category.FirstDynamicId;
        }

        Dictionary<int, IndexableTreeViewListAndIndex<AllTrackedMemoryModel.ItemData>> m_IdToIndex;

        internal bool HasIdToIndexCache => m_IdToIndex != null;

        public void ClearIdToIndexCache()
        {
            TreeModelHelpers.ClearIdToIndexCache(ref m_IdToIndex);
        }

        public AllTrackedMemoryModel Build(AllTrackedMemoryModel baseModel, IEnumerable<int> treeNodeIdFilter = null, CancellationToken cancellationToken = default)
        {
            var tree = new List<TreeViewItemData<AllTrackedMemoryModel.ItemData>>();

            var totalMemory = new MemorySize();

            if (treeNodeIdFilter != null)
            {
                var stack = new Stack<TreeViewItemData<AllTrackedMemoryModel.ItemData>>();
                foreach (var id in treeNodeIdFilter)
                {
                    // the only place where the base model has to be assumed as non-null.
                    var item = baseModel.RootNodes.GetItemById(ref m_IdToIndex, id);
                    stack.Push(item);
                }
                while (stack.Count > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var treeNode = stack.Pop();
                    // only add leaf nodes, add children to the stack to be processed
                    if (treeNode.hasChildren)
                    {
                        foreach (var child in treeNode.children)
                        {
                            stack.Push(child);
                        }
                    }
                    else
                    {
                        tree.Add(new TreeViewItemData<AllTrackedMemoryModel.ItemData>(treeNode.id, treeNode.data));
                        totalMemory += treeNode.data.TotalSize;
                    }
                }
            }
            // the base model could be null, but in an empty model, there are no selections to be made anyways.
            var model = CreateDerivedModel(tree, totalMemory, baseModel);
            return model;
        }

        /// <summary>
        /// Creates a derived model, based on a provided <paramref name="baseModel"/> and some <paramref name="rootNodes"/>.
        /// The <paramref name="baseModel"/> may be null if <paramref name="rootNodes"/> is an empty list.
        /// </summary>
        /// <param name="rootNodes"></param>
        /// <param name="totalMemory"></param>
        /// <param name="baseModel"></param>
        /// <returns></returns>
        protected AllTrackedMemoryModel CreateDerivedModel(List<TreeViewItemData<AllTrackedMemoryModel.ItemData>> rootNodes, MemorySize totalMemory, AllTrackedMemoryModel baseModel)
        {
            return new AllTrackedMemoryModel(rootNodes, totalMemory);
        }

        public AllTrackedMemoryModel Build(CachedSnapshot snapshot, in BuildArgs args)
        {
            using var _ = k_BuildMarker.Auto();

            if (!CanBuildBreakdownForSnapshot(snapshot))
                throw new UnsupportedSnapshotVersionException(snapshot);

            var tree = new List<TreeViewItemData<AllTrackedMemoryModel.ItemData>>();
            var totalMemory = new MemorySize();

            tree = BuildAllMemoryBreakdown(snapshot, args, out totalMemory);
            if (args.PathFilter != null)
                tree = BuildItemsAtPathInTreeExclusively(args.PathFilter, tree);

            var model = new AllTrackedMemoryModel(tree, totalMemory);
            return model;
        }

        bool CanBuildBreakdownForSnapshot(CachedSnapshot snapshot)
        {
            return true;
        }

        class BuildContext
        {
            public MemorySize Total { get; set; }

            /// Native memory groups
            // Index in CachedSnapshot.NativeObjects <-> size
            public Dictionary<SourceIndex, MemorySize> NativeObjectIndex2SizeMap { get; private set; }

            // Index in CachedSnapshot.NativeRootReferences <-> size
            public Dictionary<SourceIndex, MemorySize> NativeRootReference2SizeMap { get; private set; }

            // Index in CachedSnapshot.NativeRootReferences -> Index in CachedSnapshot.NativeAllocations -> size
            // or: Index in CachedSnapshot.NativeRootReferences -> Memory Label Index -> Index in CachedSnapshot.NativeAllocations -> size
            public Dictionary<SourceIndex, MemorySizeTreeNode> NativeRootReference2UnsafeAllocations2SizeMap { get; private set; }

            // All native regions not known to be used by any object or allocation (reserved memory)
            // Index of CachedSnapshot.NativeMemoryRegions <-> size
            public Dictionary<SourceIndex, MemorySize> NativeRegionName2SizeMap { get; private set; }


            /// Managed memory groups
            // All managed objects grouped by type
            // Type source <-> list of objects of that type
            public Dictionary<SourceIndex, List<TreeViewItemData<AllTrackedMemoryModel.ItemData>>> ManagedTypeName2ObjectsTreeMap { get; private set; }

            // All managed objects grouped by type and native Object Name
            // Type name <-> NativeObjectName <-> list of objects of that type
            public Dictionary<SourceIndex, Dictionary<string, List<TreeViewItemData<AllTrackedMemoryModel.ItemData>>>> ManagedTypeName2NativeName2ObjectsTreeMap { get; private set; }

            // Sum of all memory allocated in managed sections marked as virtual machine
            public MemorySize ManagedMemoryVM { get; set; }

            // Sum of all memory allocated in managed sections to GC heap and not used by any managed object
            public MemorySize ManagedMemoryReserved { get; set; }

            /// Graphics memory group
            public MemorySize UntrackedGraphicsResources { get; set; }
            public Dictionary<SourceIndex, MemorySize> GfxObjectIndex2SizeMap { get; private set; }
            public Dictionary<SourceIndex, MemorySize> GfxReservedRegionIndex2SizeMap { get; private set; }

            /// System memory regions
            // Executables
            public Dictionary<string, MemorySize> ExecutablesName2SizeMap { get; private set; }

            /// Untracked. All memory we don't know anything useful about
            public Dictionary<string, MemorySize> UntrackedRegionsName2SizeMap { get; private set; }

            /// Android platform specific (total)
            public MemorySize AndroidRuntime { get; set; }

            public BuildContext()
            {
                NativeObjectIndex2SizeMap = new Dictionary<SourceIndex, MemorySize>();
                NativeRootReference2SizeMap = new Dictionary<SourceIndex, MemorySize>();
                NativeRootReference2UnsafeAllocations2SizeMap = new Dictionary<SourceIndex, MemorySizeTreeNode>();
                NativeRegionName2SizeMap = new Dictionary<SourceIndex, MemorySize>();

                ManagedTypeName2ObjectsTreeMap = new Dictionary<SourceIndex, List<TreeViewItemData<AllTrackedMemoryModel.ItemData>>>();
                ManagedTypeName2NativeName2ObjectsTreeMap = new Dictionary<SourceIndex, Dictionary<string, List<TreeViewItemData<AllTrackedMemoryModel.ItemData>>>>();

                GfxObjectIndex2SizeMap = new Dictionary<SourceIndex, MemorySize>();
                GfxReservedRegionIndex2SizeMap = new Dictionary<SourceIndex, MemorySize>();

                ExecutablesName2SizeMap = new Dictionary<string, MemorySize>();
                UntrackedRegionsName2SizeMap = new Dictionary<string, MemorySize>();
            }
        }

        /// <summary>
        /// Takes MemoryEntriesHierarchy and builds hierarchy tree out of it
        /// </summary>
        List<TreeViewItemData<AllTrackedMemoryModel.ItemData>> BuildAllMemoryBreakdown(
            CachedSnapshot snapshot,
            in BuildArgs args,
            out MemorySize total)
        {
            var context = BuildAllMemoryContext(snapshot, args);

            // Build hierarchy out of pre-built data structures
            var rootItems = new List<TreeViewItemData<AllTrackedMemoryModel.ItemData>>();
            using (k_GenerateTreeMarker.Auto())
            {
                args.CancellationToken.ThrowIfCancellationRequested();
                if (BuildNativeTree(snapshot, args, context.NativeObjectIndex2SizeMap, context.NativeRootReference2SizeMap, context.NativeRootReference2UnsafeAllocations2SizeMap, context.NativeRegionName2SizeMap, out var nativeMemoryTree))
                    rootItems.Add(nativeMemoryTree);

                args.CancellationToken.ThrowIfCancellationRequested();
                if (BuildManagedTree(snapshot, args, context.ManagedTypeName2ObjectsTreeMap, context.ManagedTypeName2NativeName2ObjectsTreeMap, context.ManagedMemoryVM, context.ManagedMemoryReserved, out var managedMemoryTree))
                    rootItems.Add(managedMemoryTree);

                args.CancellationToken.ThrowIfCancellationRequested();
                if (BuildTreeFromGroupByNameMap(k_ExecutablesGroupName, (int)IAnalysisViewSelectable.Category.ExecutablesAndMapped, context.ExecutablesName2SizeMap, out var executablesTree, args, ObjectStatus.ExecutablesAndMapped))
                    rootItems.Add(executablesTree);

                // When we include Gfx resources we alter Untracked group to match the total size and need to make it clear in the table
                var untrackedName = args.BreakdownGfxResources ? k_UntrackedEstimatedGroupName : UntrackedGroupName;
                var selectionCategory = args.BreakdownGfxResources ? (int)IAnalysisViewSelectable.Category.UntrackedEstimated : (int)IAnalysisViewSelectable.Category.Untracked;
                if (BuildTreeFromGroupByNameMap(untrackedName, selectionCategory, context.UntrackedRegionsName2SizeMap, out var unaccountedRegionsTree, args, ObjectStatus.Untracked))
                    rootItems.Add(unaccountedRegionsTree);

                if (BuildGraphicsMemoryTree(snapshot, args, context.GfxObjectIndex2SizeMap, context.GfxReservedRegionIndex2SizeMap, out var graphicsTree))
                    rootItems.Add(graphicsTree);

                if (BuildAndroidRuntimeTree(args, context.AndroidRuntime, out var androidTree))
                    rootItems.Add(androidTree);
            }

            total = context.Total;

            return rootItems;
        }

        // TODO: Slightly unclear if this is needed or provides user value.
        // Especially since it looks like the table merges these by name (aka all of these are "<No Name>" entries) anyways?
        // It might be possible to remove and simplify this.
        const bool k_SplitNonObjectRootedGfxResourcesByResource = true;

        BuildContext BuildAllMemoryContext(
            CachedSnapshot snapshot,
            in BuildArgs args)
        {
            using var _ = k_IterateHierarchyMarker.Auto();

            var context = new BuildContext();
            var disambiguateUnityObjects = args.DisambiguateUnityObjects;

            var allocationRootsToSplit = new List<string>(MemoryProfilerSettings.AlwaysSplitRootAllocations);
            if (args.AllocationRootNamesToSplitIntoSuballocations != null)
                allocationRootsToSplit.AddRange(args.AllocationRootNamesToSplitIntoSuballocations);

            for (long i = 0; i < snapshot.NativeRootReferences.Count; i++)
            {
                var rootAreaName = snapshot.NativeRootReferences.AreaName[i];
                var rootObjectName = snapshot.NativeRootReferences.ObjectName[i];
                foreach (var rootToSplit in allocationRootsToSplit)
                {
                    if (AllocationRootNameUtility.Matches(rootToSplit, rootAreaName, rootObjectName))
                    {
                        context.NativeRootReference2UnsafeAllocations2SizeMap.Add(new SourceIndex(SourceIndex.SourceId.NativeRootReference, i), new MemorySizeTreeNode(new MemorySize(), new Dictionary<SourceIndex, MemorySizeTreeNode>()));
                        break;
                    }
                }
            }

            if (MemoryProfilerSettings.EnableUnrootedAllocationBreakdown(snapshot))
            {
                context.NativeRootReference2UnsafeAllocations2SizeMap.Add(k_FakeInvalidlyRootedAllocationIndex, new MemorySizeTreeNode(new MemorySize(), new Dictionary<SourceIndex, MemorySizeTreeNode>()));
            }

            // Extract all objects from the hierarchy and build group specific maps
            var filterArgs = args;
            var cancellationToken = args.CancellationToken;
            snapshot.EntriesMemoryMap.ForEachFlatWithResidentSize((index, address, size, residentSize, source) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var memorySize = new MemorySize(size, residentSize);

                context.Total += memorySize;

                // Add items to respective group container
                switch (source.Id)
                {
                    case SourceIndex.SourceId.NativeObject:
                        // Handled via ProcessedNativeRoots
                        break;
                    case SourceIndex.SourceId.NativeAllocation:
                        ProcessNativeAllocationForPotentialSplittingNonObjectRootedAllocationsByAllocation(snapshot, index, source, memorySize, filterArgs, context);
                        break;
                    case SourceIndex.SourceId.NativeMemoryRegion:
                        ProcessNativeRegion(snapshot, source, memorySize, context.NativeRegionName2SizeMap, context.GfxReservedRegionIndex2SizeMap);
                        break;
                    case SourceIndex.SourceId.ManagedObject:
                        ProcessPureManagedObject(snapshot, source, memorySize, filterArgs, context.ManagedTypeName2ObjectsTreeMap, disambiguateUnityObjects ? context.ManagedTypeName2NativeName2ObjectsTreeMap : null);
                        break;
                    case SourceIndex.SourceId.ManagedHeapSection:
                        ProcessManagedHeap(snapshot, source, memorySize, context);
                        break;

                    case SourceIndex.SourceId.SystemMemoryRegion:
                        ProcessSystemRegion(snapshot, source, memorySize, filterArgs, context);
                        break;

                    default:
                        Debug.Assert(false, $"Unknown memory region source id ({source.Id}), please report a bug");
                        break;
                }
            });

            MemorySize totalEstimatedGraphicsMemory = default;
            var processedNativeRoots = snapshot.ProcessedNativeRoots;
            for (long mappedProcessedRootIndex = 0; mappedProcessedRootIndex < processedNativeRoots.Count; mappedProcessedRootIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ref readonly var data = ref processedNativeRoots.Data[mappedProcessedRootIndex];
                switch (data.NativeObjectOrRootIndex.Id)
                {
                    case SourceIndex.SourceId.NativeObject:
                    {
                        ProcessUnityObject(snapshot, mappedProcessedRootIndex, in data, filterArgs, context, ref totalEstimatedGraphicsMemory);
                        break;
                    }
                    case SourceIndex.SourceId.NativeRootReference:
                    {
                        ProcessNativeRootReference(snapshot, mappedProcessedRootIndex, in data, filterArgs, context, ref totalEstimatedGraphicsMemory);
                        break;
                    }
                    default:
                        break;
                }
            }
            // handle Unknown Native allocation root
            {
                var unknownAllocationRootIndex = k_FakeInvalidlyRootedAllocationIndex;
                if (processedNativeRoots.UnrootedMemory.NativeSize.Committed > 0 &&
                    !ShouldGroupBeSplitIntoAllocations(snapshot, context.NativeRootReference2UnsafeAllocations2SizeMap, ref unknownAllocationRootIndex, out var splitGroup))
                {
                    AddItemSizeToMap(context.NativeRootReference2SizeMap, unknownAllocationRootIndex, processedNativeRoots.UnrootedMemory.NativeSize);
                }
                // the split allocation case for Unrooted allocations is handled in ProcessNativeAllocation
            }

            // handle Unknown Graphics allocation root
            if (processedNativeRoots.UnrootedGraphicsResourceIndices.Count > 0)
            {
                var indexOfFirstUnrootedGfxResource = processedNativeRoots.UnrootedGraphicsResourceIndices[0];
                if (processedNativeRoots.UnrootedMemory.GfxSize.Committed > 0)
                {
                    var size = args.BreakdownGfxResources ? processedNativeRoots.UnrootedMemory.GfxSize : new MemorySize();
                    AddItemSizeToMap(context.GfxObjectIndex2SizeMap, indexOfFirstUnrootedGfxResource, size);
                    totalEstimatedGraphicsMemory += size;
                }
                // the split allocation case for Unrooted allocations is handled in ProcessNativeAllocation
            }

            // Handle remaining graphics memory
            context.UntrackedGraphicsResources += processedNativeRoots.NativeAllocationsThatAreUntrackedGraphicsResources;
            if (k_SplitNonObjectRootedGfxResourcesByResource)
            {
                var nativeGfxResourceReferences = snapshot.NativeGfxResourceReferences;
                for (int i = 0; i < processedNativeRoots.NonObjectRootedGraphicsResourceIndices.Count; i++)
                {
                    var source = processedNativeRoots.NonObjectRootedGraphicsResourceIndices[i];

                    var size = 0UL;
                    if (args.BreakdownGfxResources)
                    {
                        size = nativeGfxResourceReferences.GfxSize[source.Index];
                        if (size == 0)
                            continue;
                    }
                    var memorySize = new MemorySize(size, 0);
                    AddItemSizeToMap(context.GfxObjectIndex2SizeMap, source, memorySize);
                    totalEstimatedGraphicsMemory += memorySize;
                }
            }

            // [Legacy] If we don't have SystemMemoryRegionsInfo, take the total value from legacy memory stats
            // Nb! If you change this, change similar code in AllTrackedMemoryModelBuilder / UnityObjectsModelBuilder / AllMemorySummaryModelBuilder
            var memoryStats = snapshot.MetaData.TargetMemoryStats;
            if (memoryStats.HasValue && !snapshot.HasSystemMemoryRegionsInfo && (memoryStats.Value.TotalVirtualMemory > 0))
            {
                var untracked = context.Total.Committed > memoryStats.Value.TotalVirtualMemory ? 0 : memoryStats.Value.TotalVirtualMemory - context.Total.Committed;

                context.UntrackedRegionsName2SizeMap[UntrackedGroupName] = new MemorySize(untracked, 0);
                context.Total = new MemorySize(memoryStats.Value.TotalVirtualMemory, 0);
            }
            // Add graphics resources to context separately, as we don't have them in memory map.
            // We compile different sources, trying to come with reasonable results:
            // - Platform-specific reported usage (memoryStats.Value.GraphicsUsedMemory)
            // - Sum of all system regions identified to be possible graphics resource mapping
            // - Estimated size of all tracked graphics resources created
            // after that we reassign "untracked" memory to the estimated graphics resources size
            {
                var graphicsUsedMemory = memoryStats?.GraphicsUsedMemory ?? 0;
                // Compensate if system regions graphics regions are smaller than platform-reported value
                var untrackedToReassign = new MemorySize();
                if (args.BreakdownGfxResources && (context.UntrackedGraphicsResources.Committed < graphicsUsedMemory))
                {
                    untrackedToReassign = new MemorySize(graphicsUsedMemory - context.UntrackedGraphicsResources.Committed, 0);
                    context.UntrackedGraphicsResources = new MemorySize(graphicsUsedMemory, 0);
                }

                // If accounted "untracked" graphics memory is less than estimated, reassign untracked memory
                // to graphics resources. Otherwise, if we have more regions than estimated, just create "untracked" entity
                if (totalEstimatedGraphicsMemory.Committed > context.UntrackedGraphicsResources.Committed)
                {
                    untrackedToReassign += totalEstimatedGraphicsMemory - context.UntrackedGraphicsResources;
                    context.UntrackedGraphicsResources = new MemorySize();
                }
                else
                {
                    context.UntrackedGraphicsResources -= totalEstimatedGraphicsMemory;
                }

                // Add untracked graphics resources to untracked map
                if (context.UntrackedGraphicsResources.Committed > 0 && SearchFilter(args, UntrackedGroupName, k_UntrackedGraphicsName, ObjectStatus.Untracked))
                    AddItemSizeToMap(context.UntrackedRegionsName2SizeMap, k_UntrackedGraphicsName, context.UntrackedGraphicsResources);

                // Reduce untracked
                if (untrackedToReassign.Committed > 0)
                    ReduceUntrackedByGraphicsResourcesSize(context.UntrackedRegionsName2SizeMap, untrackedToReassign);
            }

            return context;
        }

        [MethodImpl(MethodImplementationHelper.AggressiveInlining)]
        void AddItemSizeToMap<TKey>(Dictionary<TKey, MemorySize> map, TKey key, MemorySize itemSize)
        {
            if (map.TryGetValue(key, out var itemTotals))
                map[key] = itemTotals + itemSize;
            else
                map.Add(key, itemSize);
        }

        [MethodImpl(MethodImplementationHelper.AggressiveInlining)]
        bool SearchFilter(in BuildArgs args, in string scope, in string name = null, ObjectStatus objectStatus = ObjectStatus.None)
        {
            if (args.SearchFilter == null)
                return true;

            using var mainGroupFilter = args.SearchFilter.OpenScope(scope, objectStatus);
            // Gate by this item's OWN status plus a text match on its name/scope. Pass the real objectStatus
            // (not default/None), since that is what makes Passes apply the exclusive status mask to this item.
            // Deliberately do NOT fall back to ScopePasses here: an exclusive status mask must hard-exclude an
            // item whose status isn't selected even when an ancestor scope matched — only inclusive filters
            // propagate a parent match down to children (which is why Roots & Impact converts an exclusive mask
            // to inclusive unless flattened).
            return mainGroupFilter.Passes(name ?? scope, objectStatus);
        }

        // Only handles splitting non-UnityObject rooted allocations by allocation where requested.
        // Everything else in terms of Native Allocations is handled via ProcessedNativeRoots
        void ProcessNativeAllocationForPotentialSplittingNonObjectRootedAllocationsByAllocation(
            CachedSnapshot snapshot,
            long memoryMapEntryIndex,
            SourceIndex source,
            MemorySize size,
            in BuildArgs args,
            BuildContext context)
        {
            var nativeAllocations = snapshot.NativeAllocations;
            var rootReferenceId = nativeAllocations.RootReferenceId[source.Index];

            if (snapshot.UseDeviceMemoryForGraphics && snapshot.EntriesMemoryMap.GetPointType(source) == EntriesMemoryMapCache.PointType.Device)
            {
                // Handled via ProcessedNativeRoots.NativeAllocationsThatAreUntrackedGraphicsResources
                return;
            }

            SourceIndex groupSource = new SourceIndex();
            if (rootReferenceId >= NativeRootReferenceEntriesCache.FirstValidRootIndex)
            {
                // Is this allocation associated with a native object?
                if (snapshot.NativeObjects.RootReferenceIdToIndex.TryGetValue(rootReferenceId, out var objectIndex))
                {
                    // Handled via ProcessedNativeRoots
                    return;
                }

                // Extract root reference.
                if (snapshot.NativeRootReferences.IdToIndex.TryGetValue(rootReferenceId, out long groupIndex))
                {
                    groupSource = new SourceIndex(SourceIndex.SourceId.NativeRootReference, groupIndex);
                }
            }
            else
            {
                groupSource = k_FakeInvalidlyRootedAllocationIndex;
            }

            if (ShouldGroupBeSplitIntoAllocations(snapshot, context.NativeRootReference2UnsafeAllocations2SizeMap, ref groupSource, out var splitGroup))
            {
                if (snapshot.NativeAllocationSites?.Count > 0)
                {
                    var siteId = snapshot.NativeAllocations.AllocationSiteId[source.Index];
                    var memLabelSourceIndex = snapshot.NativeAllocationSites.GetMemLabel(siteId);

                    if (splitGroup.ChildNodes == null)
                        splitGroup.ChildNodes = new Dictionary<SourceIndex, MemorySizeTreeNode>();
                    splitGroup = splitGroup.ChildNodes.GetOrAdd(memLabelSourceIndex);
                }

                if (splitGroup.ChildNodes == null)
                    splitGroup.ChildNodes = new Dictionary<SourceIndex, MemorySizeTreeNode>();

                if (!splitGroup.ChildNodes.TryAdd(source, new MemorySizeTreeNode(size)))
                {
                    //#if DEBUG_VALIDATION
                    //                    // Native Allocations can apparently get split appart in the Memory Map Entries, presummably because they fell out of range of their encompassing region?
                    //                    // This might be valid where we stitch regions together?
                    //                    if (groupSource.Valid && groupSource.Id == SourceIndex.SourceId.NativeRootReference)
                    //                    {
                    //                        var memoryMapData = snapshot.EntriesMemoryMap.Data;
                    //                        var encompassingMemoryRegion = default(SourceIndex);
                    //                        var previousEntry = default(SourceIndex);
                    //                        long previousEntryIndex = 0;
                    //                        var memoryRegionEncompassingPreviousEntry = default(SourceIndex);
                    //                        for (long i = memoryMapEntriyIndex - 1; i >= 0; --i)
                    //                        {
                    //                            var entrySource = memoryMapData[i].Source;
                    //                            if (!encompassingMemoryRegion.Valid &&
                    //                                (entrySource.Id == SourceIndex.SourceId.NativeMemoryRegion
                    //                                || entrySource.Id == SourceIndex.SourceId.NativeMemoryRegion))
                    //                                encompassingMemoryRegion = memoryMapData[i].Source;
                    //                            if(!previousEntry.Valid && entrySource == source)
                    //                            {
                    //                                previousEntry = entrySource;
                    //                                previousEntryIndex = i;
                    //                            }

                    //                            if(previousEntry.Valid && !memoryRegionEncompassingPreviousEntry.Valid &&
                    //                                (entrySource.Id == SourceIndex.SourceId.NativeMemoryRegion
                    //                                || entrySource.Id == SourceIndex.SourceId.NativeMemoryRegion))
                    //                                memoryRegionEncompassingPreviousEntry = entrySource;
                    //                            if (previousEntry.Valid && encompassingMemoryRegion.Valid && memoryRegionEncompassingPreviousEntry.Valid)
                    //                                break;
                    //                        }
                    //                        Debug.Log($"Native Allocation at index {source.Index} address 0x{string.Format("{0:X16}", nativeAllocations.Address[source.Index])} Allocator {snapshot.NativeRootReferences.ObjectName[groupSource.Index]} was already processed." +
                    //                            $"\nPrevious accumulated allocation size was {splitGroup[source]}, additional size is {size} reaching a total of {splitGroup[source] + size}, reported allocation size is {snapshot.NativeAllocations.Size[source.Index]}" +
                    //                            (previousEntry.Valid && encompassingMemoryRegion.Valid && memoryRegionEncompassingPreviousEntry.Valid ?
                    //                            $"\nPrevious entry exists and is in region {memoryRegionEncompassingPreviousEntry.GetName(snapshot)}, current region is {encompassingMemoryRegion.GetName(snapshot)}": ""));
                    //                    }
                    //#endif
                    splitGroup.ChildNodes[source].MemorySize += size;
                }
                if (snapshot.NativeAllocationSites?.Count > 0)
                    splitGroup.MemorySize += size;

                AddItemSizeToMap(context.NativeRootReference2SizeMap, groupSource, size);
            }
            //else Handled via ProcessedNativeRoots
        }

        bool ShouldGroupBeSplitIntoAllocations(
            CachedSnapshot snapshot,
            Dictionary<SourceIndex, MemorySizeTreeNode> nativeRootReference2UnsafeAllocations2SizeMap,
            ref SourceIndex groupSource, out MemorySizeTreeNode splitGroup)
        {
            if (nativeRootReference2UnsafeAllocations2SizeMap.TryGetValue(groupSource, out var rootReferenceGroup))
            {
                splitGroup = rootReferenceGroup;
                return true;
            }
            else if (MemoryProfilerSettings.EnableUnrootedAllocationBreakdown(snapshot) &&
                (!groupSource.Valid && nativeRootReference2UnsafeAllocations2SizeMap.TryGetValue(k_FakeInvalidlyRootedAllocationIndex, out var unknownGroup)))
            {
                groupSource = k_FakeInvalidlyRootedAllocationIndex;
                splitGroup = unknownGroup;
                return true;
            }
            splitGroup = default;
            return false;
        }

        void ProcessNativeRegion(
            CachedSnapshot snapshot,
            SourceIndex source,
            MemorySize size,
            Dictionary<SourceIndex, MemorySize> regionsTotalMap,
            Dictionary<SourceIndex, MemorySize> gpuSizesMap)
        {
            var memIndex = snapshot.NativeMemoryRegions.ParentIndex[source.Index];
            if (snapshot.UseDeviceMemoryForGraphics && snapshot.NativeMemoryRegions.GPUAllocatorIndices.Contains(memIndex))
                AddItemSizeToMap(gpuSizesMap, source, size);
            else
                AddItemSizeToMap(regionsTotalMap, source, size);
        }

        void ProcessNativeRootReference(
            CachedSnapshot snapshot,
            long mappedProcessedRootIndex,
            in ProcessedNativeRoot data,
            in BuildArgs args,
            BuildContext context,
            ref MemorySize totalEstimatedGraphicsMemory
            )
        {
            ref readonly var itemIndex = ref data.NativeObjectOrRootIndex;
            ref readonly var size = ref data.AccumulatedRootSizes;

            if (itemIndex == snapshot.NativeRootReferences.VMRootReferenceIndex)
            {
                context.ManagedMemoryVM += size.NativeSize;
                return;
            }

            var splitItemIndex = itemIndex;
            if (!ShouldGroupBeSplitIntoAllocations(snapshot, context.NativeRootReference2UnsafeAllocations2SizeMap, ref splitItemIndex, out var splitGroup))
            {
                AddItemSizeToMap(context.NativeRootReference2SizeMap, splitItemIndex, size.NativeSize);
            } // the split allocation case for Unrooted allocations is handled in ProcessNativeAllocation

            if (!k_SplitNonObjectRootedGfxResourcesByResource
                && data.AssociatedGraphicsResourceIndex.Valid)
            {
                var gfxSizeToAdd = size.GfxSize;
                if (args.BreakdownGfxResources)
                {
                    if (size.GfxSize.Committed == 0)
                        return;
                }
                else
                {
                    // When not breaking down Gfx Resources, do list those that have graphics sizes but list them with a size 0
                    gfxSizeToAdd = new MemorySize();
                }
                AddItemSizeToMap(context.GfxObjectIndex2SizeMap, itemIndex, gfxSizeToAdd);
                totalEstimatedGraphicsMemory += gfxSizeToAdd;
            }
        }

        void ProcessUnityObject(
            CachedSnapshot snapshot,
            long mappedProcessedRootIndex,
            in ProcessedNativeRoot data,
            in BuildArgs args,
            BuildContext context,
            ref MemorySize totalEstimatedGraphicsMemory)
        {
            ref readonly var nativeSource = ref data.NativeObjectOrRootIndex;
            ref readonly var size = ref data.AccumulatedRootSizes;

            // Handle Graphics entry
            if (!args.BreakdownGfxResources || size.GfxSize.Committed > 0)
            {
                // When not breaking down Gfx Resources, do list those that have graphics sizes but list them with a size 0
                var gfxSizeToAdd = args.BreakdownGfxResources ? size.GfxSize : default;
                AddItemSizeToMap(context.GfxObjectIndex2SizeMap, nativeSource, gfxSizeToAdd);
                totalEstimatedGraphicsMemory += gfxSizeToAdd;
            }

            // Handle Native entry
            AddItemSizeToMap(context.NativeObjectIndex2SizeMap, nativeSource, size.NativeSize);

            // Handle Managed entry
            var managedIndex = snapshot.NativeObjects.ManagedObjectIndex[nativeSource.Index];
            if (size.ManagedSize.Committed > 0 && managedIndex >= ManagedData.FirstValidObjectIndex)
            {
                ref readonly var managedObject = ref snapshot.CrawledData.ManagedObjects[managedIndex];
                var nativeObjectIndex = nativeSource.Index;
                if (nativeObjectIndex < CachedSnapshot.NativeObjectEntriesCache.FirstValidObjectIndex)
                    return;
                // to add the object to corresponding type entry in the map, we need a valid type.
                var managedTypeIndex = managedObject.ITypeDescription;
                if (managedTypeIndex < 0)
                    return;

                string id = null;
                var name = nativeSource.GetName(snapshot);
                if (args.DisambiguateUnityObjects && nativeObjectIndex > 0)
                {
                    id = NativeObjectTools.ProduceNativeObjectNameAndId(nativeObjectIndex, snapshot);
                }

                var groupSource = new SourceIndex(SourceIndex.SourceId.ManagedType, managedTypeIndex);
                var managedSource = new SourceIndex(SourceIndex.SourceId.ManagedObject, managedIndex);

                // Grab precomputed status before search filter so it can be searched
                var managedStatus = snapshot.ObjectStatusComputation.GetStatus(managedSource);

                if (args.SearchFilter != null)
                {
                    using var outerGroupScope = args.SearchFilter.OpenScope(ManagedGroupName);
                    using var innerGroupScope = args.SearchFilter.OpenScope(k_ManagedObjectsGroupName);
                    // optimization, don't generate managed type name if the scope already passes
                    if (!innerGroupScope.ScopePasses)
                    {
                        using var typeScope = args.SearchFilter.OpenScope(groupSource.GetName(snapshot));
                        using var nameScope = args.SearchFilter.OpenScope(name);
                        // if id == null, Passes(null, ...) falls back to ScopePasses (checks if a parent scope matched)
                        if (!nameScope.ScopePasses && !nameScope.Passes(id, managedStatus))
                            return;
                    }
                }

                // Create item for managed object.
                var treeItem = new TreeViewItemData<AllTrackedMemoryModel.ItemData>(
                    m_ItemId++,
                    new AllTrackedMemoryModel.ItemData(
                        id ?? name,
                        size.ManagedSize,
                        managedSource,
                        status: managedStatus)
                );

                //  add it to the map
                if (id != null)
                {
                    var namedObjectsOfThisType = context.ManagedTypeName2NativeName2ObjectsTreeMap.GetOrAdd(groupSource);
                    namedObjectsOfThisType.GetAndAddToListOrCreateList(name, treeItem);
                }
                else
                {
                    context.ManagedTypeName2ObjectsTreeMap.GetAndAddToListOrCreateList(groupSource, treeItem);
                }
            }
        }

        void ProcessPureManagedObject(
            CachedSnapshot snapshot,
            SourceIndex source,
            MemorySize size,
            in BuildArgs args,
            Dictionary<SourceIndex, List<TreeViewItemData<AllTrackedMemoryModel.ItemData>>> managedTypeObjectsMap,
            Dictionary<SourceIndex, Dictionary<string, List<TreeViewItemData<AllTrackedMemoryModel.ItemData>>>> managedType2Name2ObjectsMap = null)
        {
            ref readonly var managedObject = ref snapshot.CrawledData.ManagedObjects[source.Index];
            var nativeObjectIndex = managedObject.NativeObjectIndex;
            if (nativeObjectIndex >= CachedSnapshot.NativeObjectEntriesCache.FirstValidObjectIndex)
                // Managed Objects associated with a Native Object are Handled via ProcessedNativeRoots
                return;

            var name = source.GetName(snapshot);

            // to add the object to corresponding type entry in the map, we need a valid type.
            var managedTypeIndex = managedObject.ITypeDescription;
            if (managedTypeIndex < 0)
                return;

            var groupSource = new SourceIndex(SourceIndex.SourceId.ManagedType, managedTypeIndex);

            // Grab precomputed status before search filter so it can be searched
            var pureObjectStatus = snapshot.ObjectStatusComputation.GetStatus(source);

            if (args.SearchFilter != null)
            {
                using var outerGroupScope = args.SearchFilter.OpenScope(ManagedGroupName);
                using var innerGroupScope = args.SearchFilter.OpenScope(k_ManagedObjectsGroupName);
                // optimization, don't generate managed type name if the scope already passes
                if (!innerGroupScope.ScopePasses)
                {
                    using var typeScope = args.SearchFilter.OpenScope(groupSource.GetName(snapshot));
                    if (!typeScope.Passes(name, pureObjectStatus))
                        return;
                }
            }

            // Create item for managed object.
            var treeItem = new TreeViewItemData<AllTrackedMemoryModel.ItemData>(
                m_ItemId++,
                new AllTrackedMemoryModel.ItemData(
                    name,
                    size,
                    source,
                    status: pureObjectStatus)
            );

            managedTypeObjectsMap.GetAndAddToListOrCreateList(groupSource, treeItem);
        }

        void ProcessManagedHeap(
            CachedSnapshot snapshot,
            SourceIndex source,
            MemorySize size,
            BuildContext context)
        {
            var managedHeaps = snapshot.ManagedHeapSections;
            var sectionType = managedHeaps.SectionType[source.Index];
            switch (sectionType)
            {
                case MemorySectionType.VirtualMachine:
                    context.ManagedMemoryVM += size;
                    break;
                case MemorySectionType.GarbageCollector:
                    context.ManagedMemoryReserved += size;
                    break;
                default:
                    Debug.Assert(false, $"Unknown managed memory section type ({sectionType}), plese report a bug.");
                    break;
            }
        }

        void ProcessSystemRegion(
            CachedSnapshot snapshot,
            SourceIndex source,
            MemorySize size,
            in BuildArgs args,
            BuildContext context)
        {
            var name = source.GetName(snapshot);

            var regionType = snapshot.EntriesMemoryMap.GetPointType(source);
            switch (regionType)
            {
                case EntriesMemoryMapCache.PointType.Mapped:
                {
                    if (SearchFilter(args, k_ExecutablesGroupName, name, ObjectStatus.ExecutablesAndMapped))
                        AddItemSizeToMap(context.ExecutablesName2SizeMap, name, size);
                    break;
                }
                case EntriesMemoryMapCache.PointType.Shared:
                case EntriesMemoryMapCache.PointType.Untracked:
                {
                    if (SearchFilter(args, UntrackedGroupName, name, ObjectStatus.Untracked))
                        AddItemSizeToMap(context.UntrackedRegionsName2SizeMap, name, size);
                    break;
                }
                case EntriesMemoryMapCache.PointType.Device:
                {
                    // Keep graphics in untracked if we don't detail graphics resources
                    if (!args.BreakdownGfxResources)
                    {
                        if (SearchFilter(args, UntrackedGroupName, name, ObjectStatus.Untracked))
                            AddItemSizeToMap(context.UntrackedRegionsName2SizeMap, name, size);
                    }
                    else
                        context.UntrackedGraphicsResources += size;
                    break;
                }
                case EntriesMemoryMapCache.PointType.AndroidRuntime:
                {
                    context.AndroidRuntime += size;
                    break;
                }

                default:
                    Debug.Assert(false, $"Unknown memory region type ({regionType}), please report a bug.");
                    break;
            }
        }

        void ReduceUntrackedByGraphicsResourcesSize(Dictionary<string, MemorySize> untrackedMap, MemorySize graphicsMemorySize)
        {
            // Sort by size, biggest first
            var untrackedMem = new List<KeyValuePair<string, MemorySize>>(untrackedMap);
            untrackedMem.Sort((l, r) => -l.Value.Committed.CompareTo(r.Value.Committed));
            for (int i = 0; i < untrackedMem.Count; i++)
            {
                var item = untrackedMem[i];
                if (item.Value.Committed > graphicsMemorySize.Committed)
                {
                    untrackedMap[item.Key] = new MemorySize(item.Value.Committed - graphicsMemorySize.Committed, 0);
                    return;
                }

                graphicsMemorySize -= item.Value;
                untrackedMap.Remove(item.Key);
            }
        }

        MemorySize SumListMemorySize(List<TreeViewItemData<AllTrackedMemoryModel.ItemData>> tree)
        {
            var total = new MemorySize();
            foreach (var item in tree)
                total += item.data.TotalSize;

            return total;
        }

        static ObjectStatusWarningInfo AggregateWarningInfo(List<TreeViewItemData<AllTrackedMemoryModel.ItemData>> items)
        {
            var result = default(ObjectStatusWarningInfo);
            for (int i = 0; i < items.Count; i++)
                result |= items[i].data.WarningInfo;
            return result;
        }

        bool BuildNativeTree(
            CachedSnapshot snapshot,
            in BuildArgs args,
            Dictionary<SourceIndex, MemorySize> nativeObjectIndex2TotalMap,
            Dictionary<SourceIndex, MemorySize> nativeRootReference2TotalMap,
            Dictionary<SourceIndex, MemorySizeTreeNode> nativeRootReference2UnsafeAllocations2SizeMap,
            Dictionary<SourceIndex, MemorySize> nativeRegionIndex2TotalMap,
            out TreeViewItemData<AllTrackedMemoryModel.ItemData> tree)
        {
            var treeItems = new List<TreeViewItemData<AllTrackedMemoryModel.ItemData>>();

            using var mainGroupScope = args.SearchFilter?.OpenScope(k_NativeGroupName);
            // Build Native Objects tree
            {
                using var subGroupScope = args.SearchFilter?.OpenScope(k_NativeObjectsGroupName);
                SourceIndex NativeObjectIndex2GroupKey(SourceIndex x) => new SourceIndex(SourceIndex.SourceId.NativeType, snapshot.NativeObjects.NativeTypeArrayIndex[x.Index]);

                string NativeObjectIndex2Name(SourceIndex x) => x.GetName(snapshot);

                string GroupKey2Name(SourceIndex x) => x.GetName(snapshot);
                static SourceIndex GroupKey2Index(SourceIndex x) => x;

                if (args.DisambiguateUnityObjects)
                {
                    string NativeObjectIndex2InstanceId(SourceIndex x) => NativeObjectTools.ProduceNativeObjectNameAndId(x.Index, snapshot);

                    GroupItemsNested(snapshot, nativeObjectIndex2TotalMap, NativeObjectIndex2InstanceId, NativeObjectIndex2Name, NativeObjectIndex2GroupKey, GroupKey2Index, GroupKey2Name, false, out var nativeObjectsGroupName2TreeMap, args.SearchFilter, args.CancellationToken);
                    if (BuildTreeFromGroupByIdMap(k_NativeObjectsGroupName, m_ItemId++, false, GroupKey2Name, GroupKey2Index, nativeObjectsGroupName2TreeMap, out var unityObjectsRoot))
                        treeItems.Add(unityObjectsRoot);
                }
                else
                {
                    GroupItems(snapshot, nativeObjectIndex2TotalMap, NativeObjectIndex2Name, NativeObjectIndex2GroupKey, GroupKey2Name, false, out var nativeObjectsGroupName2TreeMap, in args);
                    if (BuildTreeFromGroupByIdMap(k_NativeObjectsGroupName, m_ItemId++, false, GroupKey2Name, GroupKey2Index, nativeObjectsGroupName2TreeMap, out var unityObjectsRoot))
                        treeItems.Add(unityObjectsRoot);
                }
            }

            // Build Unity Subsystems tree
            {
                using var subGroupScope = args.SearchFilter?.OpenScope(k_NativeSubsystemsGroupName);
                string NativeRootReference2Name(SourceIndex x) => x.Id != SourceIndex.SourceId.NativeRootReference ? CachedSnapshot.UnrootedItemName : snapshot.NativeRootReferences.ObjectName[x.Index];
                string NativeRootReference2GroupKey(SourceIndex x) => x.Id != SourceIndex.SourceId.NativeRootReference ? CachedSnapshot.UnrootedItemName : snapshot.NativeRootReferences.AreaName[x.Index];
                static string GroupKey2Name(string x) => x;
                string Allocation2Name(SourceIndex source) =>
                    source.Id switch
                    {
                        SourceIndex.SourceId.NativeAllocation => NativeAllocationTools.ProduceNativeAllocationName(source, snapshot, truncateTypeNames: true),
                        _ => source.GetName(snapshot)
                    };

                GroupItems(snapshot, nativeRootReference2TotalMap, NativeRootReference2Name, NativeRootReference2GroupKey, GroupKey2Name, false, out var nativeRootReferenceGroupName2TreeMap, in args, nativeRootReference2UnsafeAllocations2SizeMap, Allocation2Name);
                // MemoryLabel area and object names may use '.' and '/' to define sub-groups.
                nativeRootReferenceGroupName2TreeMap = NestByHierarchicalNames(nativeRootReferenceGroupName2TreeMap);

                SourceIndex GroupKey2Index(string x) => new SourceIndex();
                // The "Unrooted" subsystem group gets its own Selection Details description, shared with the Roots &
                // Impact "Unrooted Native Subsystem Allocations" bucket; the other subsystem groups use dynamic ids.
                static int SubGroupCategory(string groupName) => groupName == CachedSnapshot.UnrootedItemName
                    ? (int)IAnalysisViewSelectable.Category.UnrootedNativeSubsystemAllocations
                    : -1;
                if (BuildTreeFromGroupByIdMap(k_NativeSubsystemsGroupName, m_ItemId++, false, GroupKey2Name, GroupKey2Index, nativeRootReferenceGroupName2TreeMap, out var unitySubsystemsRoot, subGroupNameToCategoryId: SubGroupCategory))
                    treeItems.Add(unitySubsystemsRoot);
            }

            // Build Native Memory Regions tree, which are "Reserved" memory
            {
                using var subGroupScope = args.SearchFilter?.OpenScope(k_ReservedItemName);
                string NativeRootRegion2Name(SourceIndex x) => x.GetName(snapshot);
                SourceIndex NativeRootRegion2GroupKey(SourceIndex x) => new SourceIndex(SourceIndex.SourceId.NativeMemoryRegion, snapshot.NativeMemoryRegions.ParentIndex[x.Index]);

                string GroupIndex2Name(SourceIndex x) => x.GetName(snapshot);
                GroupItems(snapshot, nativeRegionIndex2TotalMap, NativeRootRegion2Name, NativeRootRegion2GroupKey, GroupIndex2Name, false, out var nativeRegionName2TreeMap, in args);
                if (args.BreakdownNativeReserved)
                {
                    static SourceIndex GroupKey2Index(SourceIndex x) => x;
                    if (BuildTreeFromGroupByIdMap(k_ReservedItemName, (int)IAnalysisViewSelectable.Category.NativeReserved, false, GroupIndex2Name, GroupKey2Index, nativeRegionName2TreeMap, out var unityRegionsRoot))
                        treeItems.Add(unityRegionsRoot);
                }
                else
                {
                    if (BuildSingleFromGroupByIdMap(args, k_ReservedItemName, (int)IAnalysisViewSelectable.Category.NativeReserved, nativeRegionName2TreeMap, out var unityRegionsRoot, ObjectStatus.Reserved))
                        treeItems.Add(unityRegionsRoot);
                }
            }

            // Add root item
            if (treeItems.Count > 0)
            {
                var totals = SumListMemorySize(treeItems);

                tree = new TreeViewItemData<AllTrackedMemoryModel.ItemData>(
                    (int)IAnalysisViewSelectable.Category.Native,
                    new AllTrackedMemoryModel.ItemData(
                        k_NativeGroupName,
                        totals,
                        new SourceIndex(),
                        childCount: treeItems.Count)
                    { WarningInfo = AggregateWarningInfo(treeItems) },
                    treeItems);
                return true;
            }

            tree = default;
            return false;
        }

        bool BuildManagedTree(
            CachedSnapshot snapshot,
            in BuildArgs args,
            Dictionary<SourceIndex, List<TreeViewItemData<AllTrackedMemoryModel.ItemData>>> managedObjectsMap,
            Dictionary<SourceIndex, Dictionary<string, List<TreeViewItemData<AllTrackedMemoryModel.ItemData>>>> managedObjectTypes2NativeNames2ObjectsMap,
            MemorySize managedMemoryVM,
            MemorySize managedMemoryReserved,
            out TreeViewItemData<AllTrackedMemoryModel.ItemData> tree)
        {
            var treeItems = new List<TreeViewItemData<AllTrackedMemoryModel.ItemData>>();

            // Build managed objects tree
            string GroupKey2Name(SourceIndex x) => x.GetName(snapshot);
            static SourceIndex GroupKey2Index(SourceIndex x) => x;
            if (args.DisambiguateUnityObjects)
            {
                if (BuildTreeFromGroupByIdMap(k_ManagedObjectsGroupName, m_ItemId++, false, GroupKey2Name, GroupKey2Index, managedObjectTypes2NativeNames2ObjectsMap, out var managedObjectsRoot, managedObjectsMap))
                    treeItems.Add(managedObjectsRoot);
            }
            else if (BuildTreeFromGroupByIdMap(k_ManagedObjectsGroupName, m_ItemId++, false, GroupKey2Name, GroupKey2Index, managedObjectsMap, out var managedObjectsRoot))
                treeItems.Add(managedObjectsRoot);

            // SearchFilter doesn't have to be applied to the managed objects, as their Tree is already fully build by the context builder and filtered right there
            using var mainGroupScope = args.SearchFilter?.OpenScope(ManagedGroupName);
            // Add the VirtualMachine memory usage.
            if (PassesStatusFilter(args, k_ManagedVMGroupName, ObjectStatus.VirtualMachine))
            {
                treeItems.Add(new TreeViewItemData<AllTrackedMemoryModel.ItemData>(
                (int)IAnalysisViewSelectable.Category.VirtualMachineMemory,
                new AllTrackedMemoryModel.ItemData(
                    k_ManagedVMGroupName,
                    managedMemoryVM,
                    new SourceIndex())
                { WarningInfo = ObjectStatusWarningInfo.FromStatus(ObjectStatus.VirtualMachine) }));
            }

            // Add "Reserved" — managed heap sections that don't contain live objects.
            if (PassesStatusFilter(args, k_ReservedItemName, ObjectStatus.Reserved))
            {
                treeItems.Add(new TreeViewItemData<AllTrackedMemoryModel.ItemData>(
                    (int)IAnalysisViewSelectable.Category.ManagedReserved,
                    new AllTrackedMemoryModel.ItemData(
                        k_ReservedItemName,
                        managedMemoryReserved,
                        new SourceIndex())
                    { WarningInfo = ObjectStatusWarningInfo.FromStatus(ObjectStatus.Reserved) }));
            }

            // Add root item
            if (treeItems.Count > 0)
            {
                var totals = SumListMemorySize(treeItems);

                tree = new TreeViewItemData<AllTrackedMemoryModel.ItemData>(
                    (int)IAnalysisViewSelectable.Category.Managed,
                    new AllTrackedMemoryModel.ItemData(
                        ManagedGroupName,
                        totals,
                        new SourceIndex(),
                        childCount: treeItems.Count)
                    { WarningInfo = AggregateWarningInfo(treeItems) },
                    treeItems);
                return true;
            }

            tree = default;
            return false;
        }

        bool BuildGraphicsMemoryTree(
            CachedSnapshot snapshot,
            in BuildArgs args,
            Dictionary<SourceIndex, MemorySize> objectIndex2TotalMap,
            Dictionary<SourceIndex, MemorySize> gfxReserveRegionIndex2TotalMap,
            out TreeViewItemData<AllTrackedMemoryModel.ItemData> tree)
        {
            var treeItems = new List<TreeViewItemData<AllTrackedMemoryModel.ItemData>>();

            using var mainGroupScope = args.SearchFilter?.OpenScope(GraphicsGroupName);

            var nativeObjects = snapshot.NativeObjects;
            var nativeGfxResourceReferences = snapshot.NativeGfxResourceReferences;

            // Accessors
            SourceIndex ObjectIndex2GroupKey(SourceIndex x)
            {
                if (x.Id == SourceIndex.SourceId.None)
                    return new SourceIndex();

                return x.Id switch
                {
                    SourceIndex.SourceId.NativeObject => new SourceIndex(SourceIndex.SourceId.NativeType, nativeObjects.NativeTypeArrayIndex[x.Index]),
                    // If the allocation is not associated with any native object, try use subsystem root to identify it.
                    SourceIndex.SourceId.NativeRootReference => x,
                    SourceIndex.SourceId.GfxResource =>
                        snapshot.NativeGfxResourceReferences.RootId[x.Index] != CachedSnapshot.NativeRootReferenceEntriesCache.InvalidRootIndex ?
                        new SourceIndex(SourceIndex.SourceId.NativeRootReference, snapshot.NativeRootReferences.IdToIndex[snapshot.NativeGfxResourceReferences.RootId[x.Index]]) :
                        new SourceIndex(),
                    _ => new SourceIndex(),
                };
            }
            string ObjectIndex2Name(SourceIndex x) => x.GetName(snapshot);
            string GroupKey2Name(SourceIndex x) => x.GetName(snapshot);
            static SourceIndex GroupKey2Index(SourceIndex x) => x;

            if (gfxReserveRegionIndex2TotalMap.Count > 0)
            {
                // Build Native Memory Regions tree, which are "Reserved" memory.
                //
                // This is currently a Switch-only path, where GPU reserved regions get recorded as native reserve regions.
                string NativeRootRegion2Name(SourceIndex x) => x.GetName(snapshot);
                SourceIndex NativeRootRegion2GroupKey(SourceIndex x) => new SourceIndex(SourceIndex.SourceId.NativeMemoryRegion, snapshot.NativeMemoryRegions.ParentIndex[x.Index]);

                string GroupIndex2Name(SourceIndex x) => x.GetName(snapshot);
                GroupItems(snapshot, gfxReserveRegionIndex2TotalMap, NativeRootRegion2Name, NativeRootRegion2GroupKey, GroupIndex2Name, false, out var nativeRegionName2TreeMap, in args);

                if (args.BreakdownNativeReserved)
                {
                    static SourceIndex GroupKey2Index2(SourceIndex x) => x;
                    if (BuildTreeFromGroupByIdMap(k_ReservedItemName, (int)IAnalysisViewSelectable.Category.GraphicsReserved, false, GroupIndex2Name, GroupKey2Index2, nativeRegionName2TreeMap, out var unityRegionsRoot))
                        treeItems.Add(unityRegionsRoot);
                }
                else
                {
                    if (BuildSingleFromGroupByIdMap(args, k_ReservedItemName, (int)IAnalysisViewSelectable.Category.GraphicsReserved, nativeRegionName2TreeMap, out var unityRegionsRoot, ObjectStatus.Reserved))
                        treeItems.Add(unityRegionsRoot);
                }
            }

            // Build graphics resources tree
            // Mark items as "unreliable" if we're building without
            // including detailed resource information (it's done
            // when we want to keep real untracked).
            bool unreliable = !args.BreakdownGfxResources;
            if (args.DisambiguateUnityObjects)
            {
                string GraphicsResourceIndex2InstanceId(SourceIndex x)
                {
                    if (x.Id == SourceIndex.SourceId.NativeObject)
                        return NativeObjectTools.ProduceNativeObjectNameAndId(x.Index, snapshot);
                    // Instance ID 0 is invalid
                    return "ID: 0";
                }

                GroupItemsNested(snapshot, objectIndex2TotalMap, GraphicsResourceIndex2InstanceId, ObjectIndex2Name, ObjectIndex2GroupKey, GroupKey2Index, GroupKey2Name, unreliable, out var nestedObjectsGroupName2TreeMap, args.SearchFilter, args.CancellationToken);
                return BuildTreeFromGroupByIdMap(GraphicsGroupName, (int)IAnalysisViewSelectable.Category.Graphics, unreliable, GroupKey2Name, GroupKey2Index, nestedObjectsGroupName2TreeMap, out tree, null, treeItems);
            }
            else
            {
                GroupItems(snapshot, objectIndex2TotalMap, ObjectIndex2Name, ObjectIndex2GroupKey, GroupKey2Name, unreliable, out var objectsGroupName2TreeMap, in args);

                var selectionCategory = unreliable ? (int)IAnalysisViewSelectable.Category.GraphicsDisabled : (int)IAnalysisViewSelectable.Category.Graphics;
                return BuildTreeFromGroupByIdMap(GraphicsGroupName, selectionCategory, unreliable, GroupKey2Name, GroupKey2Index, objectsGroupName2TreeMap, out tree, treeItems);
            }
        }

        bool BuildAndroidRuntimeTree(in BuildArgs args,
            MemorySize androidRuntimeSize,
            out TreeViewItemData<AllTrackedMemoryModel.ItemData> tree)
        {
            if (PassesStatusFilter(args, k_AndroidRuntime, ObjectStatus.Untracked) && (androidRuntimeSize.Committed > 0))
            {
                tree = new TreeViewItemData<AllTrackedMemoryModel.ItemData>(
                    (int)IAnalysisViewSelectable.Category.AndroidRuntime,
                    new AllTrackedMemoryModel.ItemData(k_AndroidRuntime, androidRuntimeSize, new SourceIndex()));
                return true;
            }

            tree = default;
            return false;
        }

        void GroupItems<T>(
            CachedSnapshot snapshot,
            Dictionary<SourceIndex, MemorySize> itemIndex2SizeMap,
            Func<SourceIndex, string> itemIndex2ItemName,
            Func<SourceIndex, T> itemIndex2GroupKey,
            Func<T, string> groupKey2GroupName,
            bool unreliable,
            out Dictionary<T, List<TreeViewItemData<AllTrackedMemoryModel.ItemData>>> group2itemsMap,
            in BuildArgs args,
            Dictionary<SourceIndex, MemorySizeTreeNode> itemsToSplitByAllocation = null,
            Func<SourceIndex, string> allocation2Name = null)
        {
            group2itemsMap = new Dictionary<T, List<TreeViewItemData<AllTrackedMemoryModel.ItemData>>>();
            foreach (var item in itemIndex2SizeMap)
            {
                args.CancellationToken.ThrowIfCancellationRequested();
                var itemName = itemIndex2ItemName(item.Key);
                var itemGroupKey = itemIndex2GroupKey(item.Key);

                var itemStatus = snapshot.ObjectStatusComputation.GetStatus(item.Key);
                // optimization, don't generate group names if the scope already passes
                if (!(args.SearchFilter?.CurrentScopePasses ?? true))
                {
                    using var groupScope = args.SearchFilter.OpenScope(groupKey2GroupName(itemGroupKey));
                    if (!groupScope.ScopePasses && !groupScope.Passes(itemName, itemStatus))
                        continue;
                }
                List<TreeViewItemData<AllTrackedMemoryModel.ItemData>> listOfSingleAllocations = null;

                if (itemsToSplitByAllocation?.TryGetValue(item.Key, out var allocationSizes) ?? false)
                {
                    // Note: If VisualStudio claims this to be an error that is preventing you from attatching to Unity, try updating your Visuals Studio installation.
                    // This seems to be an issue for VisualStudio 2019. VS 2022 correctly asseses that allocationSizes is indeed initalized at this point
                    listOfSingleAllocations = new List<TreeViewItemData<AllTrackedMemoryModel.ItemData>>(allocationSizes.ChildNodes?.Count ?? 0);
                    int i = 0;
                    foreach (var allocation in allocationSizes.ChildNodes)
                    {
                        var childCount = allocation.Value.ChildNodes?.Count ?? 0;
                        var children = childCount > 0 ? new List<TreeViewItemData<AllTrackedMemoryModel.ItemData>>(childCount) : null;
                        if (childCount > 0)
                        {
                            foreach (var childAllocation in allocation.Value.ChildNodes)
                            {
                                var childName = allocation2Name?.Invoke(childAllocation.Key) ?? $"Allocation {i++}";
                                children.Add(new TreeViewItemData<AllTrackedMemoryModel.ItemData>(
                                    m_ItemId++,
                                    // Every leaf must carry its own status (e.g. Unrooted) so the status
                                    // column shows it and an exclusive status filter can include/exclude it.
                                    new AllTrackedMemoryModel.ItemData(childName, childAllocation.Value.MemorySize, childAllocation.Key)
                                    { Unreliable = unreliable, WarningInfo = ObjectStatusWarningInfo.FromStatus(snapshot.ObjectStatusComputation.GetStatus(childAllocation.Key)) }
                                    ));
                            }
                        }
                        var name = allocation2Name?.Invoke(allocation.Key) ?? $"Allocation {i++}";
                        // Carry this allocation's own status, combined with any child statuses, so the row
                        // is never statusless (and so an exclusive status filter applies to it correctly).
                        var allocationWarningInfo = ObjectStatusWarningInfo.FromStatus(snapshot.ObjectStatusComputation.GetStatus(allocation.Key))
                            | (children != null ? AggregateWarningInfo(children) : default);
                        listOfSingleAllocations.Add(new TreeViewItemData<AllTrackedMemoryModel.ItemData>(
                            m_ItemId++,
                            new AllTrackedMemoryModel.ItemData(name, allocation.Value.MemorySize, allocation.Key, childCount) { Unreliable = unreliable, WarningInfo = allocationWarningInfo },
                            children)
                            );
                    }
                }

                // Create item for native object.
                var treeItem = new TreeViewItemData<AllTrackedMemoryModel.ItemData>(
                    m_ItemId++,
                    new AllTrackedMemoryModel.ItemData(itemName, item.Value, item.Key) { Unreliable = unreliable, WarningInfo = ObjectStatusWarningInfo.FromStatus(itemStatus) | (listOfSingleAllocations != null ? AggregateWarningInfo(listOfSingleAllocations) : default) },
                    children: listOfSingleAllocations
                );

                // Add object to corresponding type entry in map.
                group2itemsMap.GetAndAddToListOrCreateList(itemGroupKey, treeItem);
            }
        }

        /// <summary>A sub-group while the hierarchy is assembled; turned into a <see cref="TreeViewItemData{T}"/> group row by <see cref="BuildChildrenOfHierarchyNode"/>.</summary>
        class NameHierarchyNode
        {
            public readonly string Name;
            /// <summary>Sub-groups, keyed by name.</summary>
            public readonly Dictionary<string, NameHierarchyNode> Children = new Dictionary<string, NameHierarchyNode>();
            /// <summary>The original items (objects) that live directly in this group.</summary>
            public readonly List<TreeViewItemData<AllTrackedMemoryModel.ItemData>> Leaves = new List<TreeViewItemData<AllTrackedMemoryModel.ItemData>>();

            public NameHierarchyNode(string name) => Name = name;

            public NameHierarchyNode GetOrAddChild(string name)
            {
                if (!Children.TryGetValue(name, out var child))
                    Children.Add(name, child = new NameHierarchyNode(name));
                return child;
            }
        }

        /// <summary>
        /// Turns '.' and '/' in area and object names into sub-groups. Returns the input unchanged if no name contains a separator.
        /// An item whose name equals that of a sub-group at the same level is placed inside that sub-group.
        /// </summary>
        internal Dictionary<string, List<TreeViewItemData<AllTrackedMemoryModel.ItemData>>> NestByHierarchicalNames(
            Dictionary<string, List<TreeViewItemData<AllTrackedMemoryModel.ItemData>>> area2Items)
        {
            // Fast path: most snapshots have no separators, so don't rebuild the tree for them.
            var needsNesting = false;
            foreach (var group in area2Items)
            {
                if (AllocationRootNameUtility.ContainsHierarchySeparator(group.Key))
                {
                    needsNesting = true;
                    break;
                }
                foreach (var item in group.Value)
                {
                    if (AllocationRootNameUtility.ContainsHierarchySeparator(item.data.Name))
                    {
                        needsNesting = true;
                        break;
                    }
                }
                if (needsNesting)
                    break;
            }
            if (!needsNesting)
                return area2Items;

            // Pass 1: sort every item into a tree of name nodes. Areas with a shared first segment end up under one root.
            var roots = new Dictionary<string, NameHierarchyNode>();
            foreach (var group in area2Items)
            {
                // The area name's last segment is the node the area's items are attached to.
                NameHierarchyNode areaNode = null;
                foreach (var areaSegment in AllocationRootNameUtility.SplitHierarchy(group.Key))
                {
                    if (areaNode != null)
                        areaNode = areaNode.GetOrAddChild(areaSegment);
                    else if (!roots.TryGetValue(areaSegment, out areaNode))
                        roots.Add(areaSegment, areaNode = new NameHierarchyNode(areaSegment));
                }

                foreach (var item in group.Value)
                {
                    // All but the last segment of the object name are sub-groups below the area; the last is the item's own display name.
                    var node = areaNode;
                    var nested = false;
                    var leafName = item.data.Name;
                    var segments = AllocationRootNameUtility.SplitHierarchy(leafName);
                    while (segments.MoveNext())
                    {
                        if (segments.IsLast)
                            leafName = segments.Current;
                        else
                        {
                            node = node.GetOrAddChild(segments.Current);
                            nested = true;
                        }
                    }

                    if (!nested)
                    {
                        node.Leaves.Add(item);
                        continue;
                    }

                    // Same item (id, size, source, children) under its shortened name.
                    var data = item.data;
                    node.Leaves.Add(new TreeViewItemData<AllTrackedMemoryModel.ItemData>(
                        item.id,
                        new AllTrackedMemoryModel.ItemData(leafName, data.TotalSize, data.Source, data.ChildCount)
                        { Unreliable = data.Unreliable, WarningInfo = data.WarningInfo },
                        item.hasChildren ? new List<TreeViewItemData<AllTrackedMemoryModel.ItemData>>(item.children) : null));
                }
            }

            // Pass 2: turn the name nodes into group rows, bottom up, so group sizes and warnings can be summed from their children.
            var result = new Dictionary<string, List<TreeViewItemData<AllTrackedMemoryModel.ItemData>>>(roots.Count);
            foreach (var root in roots)
                result.Add(root.Key, BuildChildrenOfHierarchyNode(root.Value));
            return result;
        }

        /// <summary>Builds the rows below a node: its sub-groups first, then its remaining items.</summary>
        List<TreeViewItemData<AllTrackedMemoryModel.ItemData>> BuildChildrenOfHierarchyNode(NameHierarchyNode node)
        {
            var children = new List<TreeViewItemData<AllTrackedMemoryModel.ItemData>>(node.Children.Count + node.Leaves.Count);
            var looseLeaves = new List<TreeViewItemData<AllTrackedMemoryModel.ItemData>>(node.Leaves.Count);
            foreach (var leaf in node.Leaves)
            {
                // An item named like a sibling group (e.g. "Layout" next to "Layout.Cache") moves into that group, so the tree never has two same-named siblings.
                if (node.Children.TryGetValue(leaf.data.Name, out var sameNamedGroup))
                    sameNamedGroup.Leaves.Add(leaf);
                else
                    looseLeaves.Add(leaf);
            }
            foreach (var child in node.Children.Values)
            {
                // Group rows are synthetic: they have no source of their own and take their size and warnings from their contents.
                var grandChildren = BuildChildrenOfHierarchyNode(child);
                children.Add(new TreeViewItemData<AllTrackedMemoryModel.ItemData>(
                    m_ItemId++,
                    new AllTrackedMemoryModel.ItemData(child.Name, SumListMemorySize(grandChildren), new SourceIndex(), childCount: grandChildren.Count)
                    { WarningInfo = AggregateWarningInfo(grandChildren) },
                    grandChildren));
            }
            children.AddRange(looseLeaves);
            return children;
        }

        void GroupItemsNested<T>(
            CachedSnapshot snapshot,
            Dictionary<T, MemorySize> itemIndex2SizeMap,
            Func<T, string> itemIndex2ItemID,
            Func<T, string> itemIndex2ItemName,
            Func<T, T> itemIndex2GroupId,
            Func<T, SourceIndex> itemIndex2Index,
            Func<T, string> groupKey2GroupName,
            bool unreliable,
            out Dictionary<T, Dictionary<string, List<TreeViewItemData<AllTrackedMemoryModel.ItemData>>>> typeGroup2NameGroup2ItemsMap,
            CompoundSearchFilter searchFilter,
            CancellationToken cancellationToken)
        {
            typeGroup2NameGroup2ItemsMap = new Dictionary<T, Dictionary<string, List<TreeViewItemData<AllTrackedMemoryModel.ItemData>>>>();
            foreach (var item in itemIndex2SizeMap)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var itemID = itemIndex2ItemID(item.Key);
                var itemName = itemIndex2ItemName(item.Key);
                var itemGroupId = itemIndex2GroupId(item.Key);
                var itemIndex = itemIndex2Index(item.Key);

                // optimization, don't generate group names if the scope already passes.
                // Must also enter when ExclusiveStatusFilter is active: even if the text scope passed,
                // each item still needs an individual status check against the exclusive filter.
                if (!(searchFilter?.SearchStringFilter?.CurrentScopePasses ?? true) || searchFilter?.ExclusiveStatusMask != null)
                {
                    using var groupScope = searchFilter.OpenScope(groupKey2GroupName(itemGroupId));
                    using var itemScope = searchFilter.OpenScope(itemName);

                    var status = itemIndex.Id is not SourceIndex.SourceId.None
                        ? snapshot.ObjectStatusComputation.GetStatus(itemIndex)
                        : ObjectStatus.None;
                    if (!itemScope.ScopePasses && !itemScope.Passes(itemID, status))
                        continue;
                }

                // Create item for native object.
                var treeItem = new TreeViewItemData<AllTrackedMemoryModel.ItemData>(
                    m_ItemId++,
                    new AllTrackedMemoryModel.ItemData(itemID, item.Value, itemIndex) { Unreliable = unreliable }
                );
                // Add object to corresponding type entry in map.
                var itemNameGroup = typeGroup2NameGroup2ItemsMap.GetOrAdd(itemGroupId);
                itemNameGroup.GetAndAddToListOrCreateList(itemName, treeItem);
            }
        }

        bool BuildTreeFromGroupByIdMap<T>(
            string groupName,
            int groupId,
            bool unreliable,
            Func<T, string> groupKey2Name,
            Func<T, SourceIndex> groupKey2Index,
            Dictionary<T, Dictionary<string, List<TreeViewItemData<AllTrackedMemoryModel.ItemData>>>> typeGroup2NameGroup2ItemsMap,
            out TreeViewItemData<AllTrackedMemoryModel.ItemData> tree,
            Dictionary<T, List<TreeViewItemData<AllTrackedMemoryModel.ItemData>>> typeGroup2itemsMap = null,
            List<TreeViewItemData<AllTrackedMemoryModel.ItemData>> treeItems = null,
            SourceIndex groupSourceIndex = default)
        {
            treeItems ??= new List<TreeViewItemData<AllTrackedMemoryModel.ItemData>>(typeGroup2NameGroup2ItemsMap.Count);
            foreach (var group in typeGroup2NameGroup2ItemsMap)
            {
                var itemsGroupKey = group.Key;
                var itemsTree = group.Value;

                static string nameGroupKey2Name(string nameGroupName) => nameGroupName;
                // Use the first item in each name-group as the representative SourceIndex.
                SourceIndex nameGroupKey2Index(string nameGroupName) =>
                    itemsTree.TryGetValue(nameGroupName, out var nameGroupItems) && nameGroupItems.Count > 0
                        ? nameGroupItems[0].data.Source
                        : new SourceIndex();

                // Always rebuild the root with the correct typed source from the group key
                // so the description column can display the proper type icon.
                BuildTreeFromGroupByIdMap(groupKey2Name(itemsGroupKey), m_ItemId++, unreliable, nameGroupKey2Name, nameGroupKey2Index, itemsTree, out var groupRoot, groupSourceIndex: groupKey2Index(itemsGroupKey));

                // Merge items that are directly in this group with the ones in a subgroup (built above) if there is a mix of both for this group.
                // e.g. Leaked Shells that were added to the typeGroup2itemsMap and are in the same type group
                // as other Managed Shells that are sub-grouped by the name of their native object.
                if (groupRoot.hasChildren && typeGroup2itemsMap != null && typeGroup2itemsMap.TryGetValue(itemsGroupKey, out var groupedItems))
                {
                    var children = new List<TreeViewItemData<AllTrackedMemoryModel.ItemData>>(groupRoot.children);
                    children.AddRange(groupedItems);
                    typeGroup2itemsMap.Remove(itemsGroupKey);

                    // Since the children changed, we need to rebuild the root to update its size and child count,
                    // but we can reuse the same id and source.
                    groupRoot = new TreeViewItemData<AllTrackedMemoryModel.ItemData>(
                        groupRoot.id, new AllTrackedMemoryModel.ItemData(
                            groupRoot.data.Name, SumListMemorySize(children),
                            groupKey2Index(itemsGroupKey),
                            childCount: children.Count)
                        { WarningInfo = AggregateWarningInfo(children) },
                        children);
                }
                treeItems.Add(groupRoot);
            }

            if (typeGroup2itemsMap != null && typeGroup2itemsMap.Count > 0)
            {
                BuildTreeFromGroupByIdMap(groupName, m_ItemId++, unreliable, groupKey2Name, groupKey2Index, typeGroup2itemsMap, out var groupRoot, groupSourceIndex: groupSourceIndex);
                treeItems.AddRange(groupRoot.children);
            }

            // Add root item
            if (treeItems.Count > 0)
            {
                var totalSize = SumListMemorySize(treeItems);

                tree = new TreeViewItemData<AllTrackedMemoryModel.ItemData>(
                    groupId,
                    new AllTrackedMemoryModel.ItemData(
                        groupName,
                        totalSize,
                        groupSourceIndex,
                        childCount: treeItems.Count)
                    { WarningInfo = AggregateWarningInfo(treeItems) },
                    treeItems);

                return true;
            }

            tree = default;
            return false;
        }

        bool BuildTreeFromGroupByIdMap<T>(
            string groupName,
            int groupId,
            bool unreliable,
            Func<T, string> groupKey2Name,
            Func<T, SourceIndex> groupKey2Index,
            Dictionary<T, List<TreeViewItemData<AllTrackedMemoryModel.ItemData>>> group2itemsMap,
            out TreeViewItemData<AllTrackedMemoryModel.ItemData> tree,
            List<TreeViewItemData<AllTrackedMemoryModel.ItemData>> treeItems = null,
            SourceIndex groupSourceIndex = default,
            Func<string, int> subGroupNameToCategoryId = null)
        {
            treeItems ??= new List<TreeViewItemData<AllTrackedMemoryModel.ItemData>>(group2itemsMap.Count);

            foreach (var group in group2itemsMap)
            {
                var itemsTree = group.Value;
                var itemsGroupName = groupKey2Name(group.Key);

                // Calculate type size from all its objects.
                var itemsTreeSize = SumListMemorySize(itemsTree);

                // A sub-group can opt into a predefined category id (e.g. the "Unrooted" subsystem group) so it routes
                // to its own Selection Details description; everything else uses a plain incremented row id.
                var subGroupCategory = subGroupNameToCategoryId?.Invoke(itemsGroupName) ?? -1;
                var subGroupItemId = subGroupCategory >= 0 ? subGroupCategory : m_ItemId++;

                var typeItem = new TreeViewItemData<AllTrackedMemoryModel.ItemData>(
                    subGroupItemId,
                    new AllTrackedMemoryModel.ItemData(itemsGroupName, itemsTreeSize, groupKey2Index(group.Key), childCount: itemsTree.Count) { Unreliable = unreliable, WarningInfo = AggregateWarningInfo(itemsTree) },
                    itemsTree);
                treeItems.Add(typeItem);
            }

            // Add root item
            if (treeItems.Count > 0)
            {
                var totalSize = SumListMemorySize(treeItems);

                tree = new TreeViewItemData<AllTrackedMemoryModel.ItemData>(
                    groupId,
                    new AllTrackedMemoryModel.ItemData(groupName, totalSize, groupSourceIndex, childCount: treeItems.Count) { Unreliable = unreliable, WarningInfo = AggregateWarningInfo(treeItems) },
                    treeItems);

                return true;
            }

            tree = default;
            return false;
        }

        // Returns true when the item with the given logical status should be included given the
        // current search filter. Checks both the text filter and the exclusive status mask.
        static bool PassesStatusFilter(in BuildArgs args, string name, ObjectStatus status)
        {
            var filter = args.SearchFilter;
            if (filter?.ExclusiveStatusMask.HasValue == true &&
                (filter.ExclusiveStatusMask.Value & (1ul << (int)status)) == 0)
                return false;
            return filter?.PassesFlat(name, status) ?? true;
        }

        bool BuildTreeFromGroupByNameMap(
            string groupName,
            int groupId,
            Dictionary<string, MemorySize> itemsMap,
            out TreeViewItemData<AllTrackedMemoryModel.ItemData> tree,
            in BuildArgs args,
            ObjectStatus leafStatus = ObjectStatus.None)
        {
            var searchFilter = args.SearchFilter;

            // All items in this group share the same leafStatus, so one mask check covers all.
            // Short-circuit immediately if the exclusive status filter rejects this status entirely.
            if (searchFilter?.ExclusiveStatusMask.HasValue == true &&
                (searchFilter.ExclusiveStatusMask.Value & (1ul << (int)leafStatus)) == 0)
            {
                tree = default;
                return false;
            }

            var leafWarningInfo = ObjectStatusWarningInfo.FromStatus(leafStatus);
            var treeItems = new List<TreeViewItemData<AllTrackedMemoryModel.ItemData>>(itemsMap.Count);
            foreach (var kvp in itemsMap)
            {
                // Extract data
                var name = kvp.Key;
                var size = kvp.Value;

                // Apply text search filter per item when active.
                if (searchFilter != null && !searchFilter.PassesFlat(name, leafStatus))
                    continue;

                // Make tree view item
                var item = new TreeViewItemData<AllTrackedMemoryModel.ItemData>(
                    m_ItemId++,
                    new AllTrackedMemoryModel.ItemData(
                        name,
                        size,
                        new SourceIndex())
                    { WarningInfo = leafWarningInfo });
                treeItems.Add(item);
            }

            // Add root item
            if (treeItems.Count > 0)
            {
                var totalSize = SumListMemorySize(treeItems);

                tree = new TreeViewItemData<AllTrackedMemoryModel.ItemData>(
                    groupId,
                    new AllTrackedMemoryModel.ItemData(
                        groupName,
                        totalSize,
                        new SourceIndex(),
                        childCount: treeItems.Count)
                    { WarningInfo = AggregateWarningInfo(treeItems) },
                    treeItems);

                return true;
            }

            tree = default;
            return false;
        }

        bool BuildSingleFromGroupByIdMap(
            in BuildArgs args,
            string groupName,
            int groupId,
            Dictionary<SourceIndex, List<TreeViewItemData<AllTrackedMemoryModel.ItemData>>> group2itemsMap,
            out TreeViewItemData<AllTrackedMemoryModel.ItemData> tree,
            ObjectStatus objectStatus)
        {
            // As it's collapses in single item, it can be filtered out
            if (!SearchFilter(args, groupName, objectStatus: objectStatus))
            {
                tree = default;
                return false;
            }

            // Add summary item if the group isn't empty
            if (group2itemsMap.Count > 0)
            {
                var totalSize = new MemorySize();
                foreach (var group in group2itemsMap)
                    totalSize += SumListMemorySize(group.Value);

                tree = new TreeViewItemData<AllTrackedMemoryModel.ItemData>(
                    groupId,
                    // This collapsed summary row has no backing SourceIndex, so GetStatus() can't classify
                    // it. Assign the group's status explicitly so the row carries one (e.g. "Reserved")
                    // instead of None — otherwise it can't match a status filter and gets dropped when an
                    // exclusive status mask is active (even "all statuses", since None is never in the mask).
                    new AllTrackedMemoryModel.ItemData(
                        groupName,
                        totalSize,
                        new SourceIndex())
                    { WarningInfo = ObjectStatusWarningInfo.FromStatus(objectStatus) });

                return true;
            }

            tree = default;
            return false;
        }

        // Returns all items in the tree that pass the provided filterPath. Each filter is applied at one level in the tree, starting at the root. Children will be removed.
        List<TreeViewItemData<AllTrackedMemoryModel.ItemData>> BuildItemsAtPathInTreeExclusively(
            IEnumerable<ITextFilter> filterPath,
            IEnumerable<TreeViewItemData<AllTrackedMemoryModel.ItemData>> tree)
        {
            var itemsAtPath = new List<TreeViewItemData<AllTrackedMemoryModel.ItemData>>();

            var items = tree;
            var filterPathQueue = new Queue<ITextFilter>(filterPath);
            while (filterPathQueue.Count > 0)
            {
                var found = false;
                TreeViewItemData<AllTrackedMemoryModel.ItemData> itemOnPath = default;
                var filter = filterPathQueue.Dequeue();
                foreach (var item in items)
                {
                    if (filter.Passes(item.data.Name))
                    {
                        found = true;
                        itemOnPath = item;

                        // If we are at the end of the path, continue iterating to collect all siblings that match path. Otherwise break to proceed to the next level.
                        if (filterPathQueue.Count == 0)
                            itemsAtPath.Add(item);
                        else
                            break;
                    }
                }
                // Search failed.
                if (!found)
                    break;

                // Search successful so far. Proceed to the next level in the tree.
                items = itemOnPath.children;
            }

            // Reconstruct the items without children.
            var exclusiveItems = new List<TreeViewItemData<AllTrackedMemoryModel.ItemData>>(itemsAtPath.Count);
            foreach (var item in itemsAtPath)
            {
                var itemWithoutChildren = new TreeViewItemData<AllTrackedMemoryModel.ItemData>(
                    item.id,
                    item.data);
                exclusiveItems.Add(itemWithoutChildren);
            }

            return exclusiveItems;
        }

        internal readonly struct BuildArgs
        {
            public BuildArgs(
                CompoundSearchFilter searchFilter,
                IEnumerable<ITextFilter> pathFilter = null,
                bool breakdownNativeReserved = false,
                bool disambiguateUnityObjects = false,
                bool breakdownGfxResources = true,
                string[] allocationRootNamesToSplitIntoSuballocations = null,
                CancellationToken cancellationToken = default)
            {
                SearchFilter = searchFilter;
                PathFilter = pathFilter;
                BreakdownNativeReserved = breakdownNativeReserved;
                DisambiguateUnityObjects = disambiguateUnityObjects;
                BreakdownGfxResources = breakdownGfxResources;
                AllocationRootNamesToSplitIntoSuballocations = allocationRootNamesToSplitIntoSuballocations;
                CancellationToken = cancellationToken;
            }

            /// <summary>
            /// Only leaf items that pass directly or as part of their parent scope will be included.
            /// </summary>
            public CompoundSearchFilter SearchFilter { get; }

            // Only items with a path (of names) that passes this filter will be included.
            public IEnumerable<ITextFilter> PathFilter { get; }

            // If true, breakdown into separate native allocators will be added for native reserved group
            public bool BreakdownNativeReserved { get; }

            // If true, Unity Objects will be named after their Instance ID and grouped under the item which represents the name
            public bool DisambiguateUnityObjects { get; }

            // If true, breakdown graphics resources into separate groups using estimated data
            // As we don't know exact resources location, resource reassignment will be used
            // what might introduce data inconsistencies and invalidates resident memory information
            public bool BreakdownGfxResources { get; }

            // The allocation rootes listed as "<AreaName>:<ObjectName>" that should get all allocations underneath them listed separately.
            public string[] AllocationRootNamesToSplitIntoSuballocations { get; }

            public CancellationToken CancellationToken { get; }
        }
    }
}
