using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
#if !UNMANAGED_NATIVE_HASHMAP_AVAILABLE
using SiteIdToCallstackIndex = Unity.MemoryProfiler.Editor.Containers.CollectionsCompatibility.NativeHashMap<ulong, long>;
#else
using SiteIdToCallstackIndex = Unity.Collections.NativeHashMap<ulong, long>;
#endif
using Unity.MemoryProfiler.Editor.Containers;
using Unity.MemoryProfiler.Editor.UIContentData;
using UnityEditor;
using UnityEngine;
using static Unity.MemoryProfiler.Editor.CachedSnapshot;
using System.Runtime.CompilerServices;
using static Unity.MemoryProfiler.Editor.UI.SelectedItemDetailsPanel;
using Unity.MemoryProfiler.Editor.Diagnostics;

namespace Unity.MemoryProfiler.Editor.UI
{
    internal class SelectedItemDetailsForTypesAndObjects : IDisposable
    {
        // The unique refcount is currently not flat out available for all objects after crawling and would require further processing, wheras managedObjectInfo.RefCount IS available.
        // We currently don't need the refcount at scale, e.g. in a table column, but just in the Selected Item details, where it is more helpfull to match the Reference list count above it.
        // Keeping this option open in case this changes and reworking the refcount to work at scale turns out not to scale too well when we do need that refcount statt
        const bool k_UseUniqueRefCountInUI = true;
        /// <summary>
        /// The number of unique call stacks per native root is unknown up front. Cases of several thousand allocations
        /// with two-digit unique call stacks are not uncommon, so assume a reasonable count that won't over-reserve.
        /// </summary>
        const int k_AssumedDefaultCallstackCount = 10;
        /// <summary>
        /// Below this many native allocations, scanning them for a selection's call stacks is cheaper than the hop to a worker and back.
        /// </summary>
        const long k_DefaultMaxAllocationCountToBuildCallStacksSynchronously = 1_000_000;
        internal long MaxAllocationCountToBuildCallStacksSynchronously { get; set; } = k_DefaultMaxAllocationCountToBuildCallStacksSynchronously;

        internal class RegionAllocationInfo
        {
            public string RegionName;
            public ulong FirstAddress;
            public ulong AccumulatedSize;
            public long AllocationCount;
            public List<ulong> AdditionalAddresses;
        }

        internal readonly struct CallStackTextOptions
        {
            public readonly bool Clickable;
            public readonly bool Simplify;
            public readonly bool IsProSkin;
            public readonly bool ShowAddresses;
            public CallStackTextOptions(bool clickable, bool simplify, bool isProSkin, bool showAddresses)
            {
                Clickable = clickable;
                Simplify = simplify;
                IsProSkin = isProSkin;
                ShowAddresses = showAddresses;
            }
        }

        internal struct CallStackDisplayInfo
        {
            /// <summary>
            /// The first frame of the call stack that is not allocator code, or the memory label if there is none.
            /// </summary>
            public string Title;
            public string SummaryLabelContent => string.Format(TextContent.CallStackSummaryFormat, EditorUtility.FormatBytes((long)TotalAccumulatedSize), TotalAllocationCount);
            public string MemLabel;
            public ulong TotalAccumulatedSize;
            public long TotalAllocationCount;
            public string CallStackText;
            public List<KeyValuePair<int, string>> FileLinkHashes;
            public long SiteIndex;
            public CallStackTextOptions TextOptions;
            public int FirstRegionIndex;
            public Dictionary<int, RegionAllocationInfo> RegionAllocations;
            public readonly void AppendRegionAndCallstackInfo(StringBuilder contentBuilder)
            {
                contentBuilder.AppendFormat(TextContent.CallStackMemoryLabelLineFormat, MemLabel);
                contentBuilder.Append('\n');
                AppendRegionLine(contentBuilder, RegionAllocations[FirstRegionIndex]);
                foreach (var kvp in RegionAllocations)
                {
                    if (kvp.Key != FirstRegionIndex)
                        AppendRegionLine(contentBuilder, kvp.Value);
                }
                while (contentBuilder.Length > 0 && contentBuilder[contentBuilder.Length - 1] == '\n')
                    --contentBuilder.Length;
                contentBuilder.Append(CallStackText);
            }
        }

        /// <summary>
        /// Callstack group view state, preserved across toggle rebuilds for the same selection.
        /// On a new item selection it is cleared out together with the UI state and GC.Collect; on a toggle rebuild it is updated in-place.
        /// </summary>
        class CallstackGroupViewState
        {
            public List<CallStackDisplayInfo> Texts;
            public List<DynamicReplacableElement> FoldoutElements;
            public SourceIndex Source;
        }

        ObjectData m_CurrentSelectionObjectData;
        CachedSnapshot m_CachedSnapshot;
        SelectedItemDetailsPanel m_UI;
        CancellationTokenSource m_CallStackBuildCancellation;
        Task m_CallstackWorkerTask;
        int m_CallStackBuildGeneration;

        string k_StatusLabelText = TextContent.StatusRowLabel;
        string k_HintLabelText = TextContent.HintRowLabel;

        public SelectedItemDetailsForTypesAndObjects(CachedSnapshot snapshot, SelectedItemDetailsPanel detailsUI)
        {
            m_CachedSnapshot = snapshot;
            m_UI = detailsUI;
        }

        public void SetSelection(CachedSnapshot.SourceIndex source, string fallbackName = null, string fallbackDescription = null, long childCount = -1)
        {
            CancelCallStackBuildIfRunning();
            m_CurrentSelectionObjectData = ObjectData.FromSourceLink(m_CachedSnapshot, source);
            var type = UnifiedTypeAndName.GetTypeInfoForObjectData(m_CachedSnapshot, m_CurrentSelectionObjectData);
            switch (source.Id)
            {
                case CachedSnapshot.SourceIndex.SourceId.NativeObject:
                case CachedSnapshot.SourceIndex.SourceId.ManagedObject:
                    HandleObjectDetails(type, source.Id);
                    AddNoteInfoBox(fallbackDescription);
                    break;
                case CachedSnapshot.SourceIndex.SourceId.GfxResource:
                    if (m_CurrentSelectionObjectData.IsValid)
                    {
                        HandleObjectDetails(type);
                        AddNoteInfoBox(fallbackDescription);
                    }
                    else
                        HandleGfxResourceDetails(source, fallbackName, fallbackDescription);
                    break;
                case CachedSnapshot.SourceIndex.SourceId.NativeType:
                case CachedSnapshot.SourceIndex.SourceId.ManagedType:
                    HandleTypeDetails(type);
                    break;
                case CachedSnapshot.SourceIndex.SourceId.NativeAllocation:
                    HandleNativeAllocationDetails(source, fallbackName, fallbackDescription);
                    break;
                case CachedSnapshot.SourceIndex.SourceId.NativeRootReference:
                    HandleNativeRootReferenceDetails(source, fallbackName, fallbackDescription, childCount);
                    break;
                case SourceIndex.SourceId.GCHandleIndex:
                    HandleGCHandleDetails(source);
                    break;
                case SourceIndex.SourceId.Prefab:
                    HandlePrefabDetails(source);
                    break;
                case SourceIndex.SourceId.Scene:
                    HandleSceneDetails(source);
                    break;
                default:
                    break;
            }
        }

        void AddNoteInfoBox(string note)
        {
            if (string.IsNullOrEmpty(note))
                return;

            m_UI.AddInfoBox(SelectedItemDetailsPanel.GroupNameBasic, new InfoBox()
            {
                IssueLevel = (InfoBox.IssueType)SnapshotIssuesModel.IssueLevel.Info,
                Message = note,
            });
        }

        internal void HandleTypeDetails(UnifiedTypeAndName type)
        {
            if (!type.IsValid)
                return;

            m_UI.SetItemName(type);

            if (type.ManagedTypeData.IsValid)
                m_UI.SetManagedObjectInspector(type.ManagedTypeData);

            m_UI.SetDescription(TextContent.TypeDescriptionText);

            if (type.HasManagedType)
                m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, TextContent.ManagedTypeRowLabel, type.ManagedTypeName);
            if (type.HasNativeType)
                m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, TextContent.NativeTypeRowLabel, type.NativeTypeName);

            AddMemoryImpactInfo(m_CurrentSelectionObjectData.GetSourceLink(m_CachedSnapshot));
        }

        internal void HandleGCHandleDetails(CachedSnapshot.SourceIndex sourceIndex)
        {
            if (!sourceIndex.Valid)
                return;

            m_UI.SetItemName(sourceIndex);

            m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, k_StatusLabelText, TextContent.GCHandleStatus, TextContent.GCHandleHint);
            m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameHelp, k_HintLabelText, TextContent.GCHandleHint, options: SelectedItemDynamicElementOptions.PlaceFirstInGroup | SelectedItemDynamicElementOptions.SelectableLabel);
        }

        internal void HandlePrefabDetails(CachedSnapshot.SourceIndex sourceIndex)
        {
            if (!sourceIndex.Valid)
                return;
            var rootTransform = m_CachedSnapshot.SceneRoots.AllPrefabRootTransformSourceIndices[sourceIndex.Index];
            var rootTrabsformName = rootTransform.GetName(m_CachedSnapshot);
            m_UI.SetItemName(sourceIndex, $"\"{rootTrabsformName}\" : {TextContent.PrefabNameSuffix}");

            m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, TextContent.PrefabNameRowLabel, rootTrabsformName);

            m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, k_StatusLabelText, TextContent.PrefabStatus, TextContent.PrefabHint);
            m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameHelp, k_HintLabelText, TextContent.PrefabHint, options: SelectedItemDynamicElementOptions.PlaceFirstInGroup | SelectedItemDynamicElementOptions.SelectableLabel);
            AddMemoryImpactInfo(sourceIndex);
        }

        internal void HandleSceneDetails(CachedSnapshot.SourceIndex sourceIndex)
        {
            if (!sourceIndex.Valid)
                return;
            var objData = ObjectData.FromSourceLink(m_CachedSnapshot, sourceIndex);
            var sceneName = sourceIndex.GetName(m_CachedSnapshot);
            m_UI.SetItemName(sourceIndex, $"\"{sceneName}\" : {TextContent.SceneNameSuffix}");

            m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, TextContent.SceneNameRowLabel, sceneName);
            m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, TextContent.ScenePathRowLabel, objData.GetAssetPath(m_CachedSnapshot));

            if (m_CachedSnapshot.SceneRoots.DontDestroyOnLoadSceneIndex == sourceIndex.Index)
            {
                m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, k_StatusLabelText, TextContent.DontDestroyOnLoadSceneStatus, TextContent.DontDestroyOnLoadSceneHint);
                m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameHelp, k_HintLabelText, TextContent.DontDestroyOnLoadSceneHint, options: SelectedItemDynamicElementOptions.PlaceFirstInGroup | SelectedItemDynamicElementOptions.SelectableLabel);
            }
            else
                m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, k_StatusLabelText, TextContent.SceneStatus);

            AddMemoryImpactInfo(sourceIndex);
        }

        internal void HandleObjectDetails(UnifiedTypeAndName type, CachedSnapshot.SourceIndex.SourceId? rowHalf = null)
        {
            if (!m_CurrentSelectionObjectData.IsValid)
                return;

            var selectedUnityObject = new UnifiedUnityObjectInfo(m_CachedSnapshot, type, m_CurrentSelectionObjectData);

            if (!selectedUnityObject.IsValid)
            {
                if (m_CurrentSelectionObjectData.isManaged)
                {
                    HandlePureCSharpObjectDetails(type);
                }
                else
                {
                    // What even is this?
                    throw new NotImplementedException();
                }
            }
            else
            {
                HandleUnityObjectDetails(selectedUnityObject, rowHalf);
            }
        }

        internal void HandleNativeAllocationDetails(CachedSnapshot.SourceIndex source, string fallbackName, string fallbackDescription)
        {
            m_UI.SetItemName(source);
            var nativeSize = (long)m_CachedSnapshot.NativeAllocations.Size[source.Index];

            var references = new List<ObjectData>();

            var rootId = m_CachedSnapshot.NativeAllocations.RootReferenceId[source.Index];
            if (rootId >= NativeRootReferenceEntriesCache.FirstValidRootId)
            {
                if (m_CachedSnapshot.NativeObjects.RootReferenceIdToIndex.TryGetValue(rootId, out var nativeObjectIndex))
                {
                    m_UI.SetItemName(new SourceIndex(SourceIndex.SourceId.NativeObject, nativeObjectIndex));
                    m_UI.AddInfoBox(SelectedItemDetailsPanel.GroupNameBasic, new InfoBox()
                    {
                        IssueLevel = (InfoBox.IssueType)SnapshotIssuesModel.IssueLevel.Info,
                        Message = TextContent.NativeAllocationRootedByNativeObjectInfoBoxMessage,
                    });

                }
                else if (m_CachedSnapshot.NativeRootReferences.IdToIndex.TryGetValue(rootId, out var nativeRootReferenceIndex))
                {
                    m_UI.SetItemName(new SourceIndex(SourceIndex.SourceId.NativeRootReference, nativeRootReferenceIndex));
                    m_UI.AddInfoBox(SelectedItemDetailsPanel.GroupNameBasic, new InfoBox()
                    {
                        IssueLevel = (InfoBox.IssueType)SnapshotIssuesModel.IssueLevel.Info,
                        Message = TextContent.NativeAllocationRootedByNativeRootReferenceInfoBoxMessage,
                    });
                }
            }

            AddNoteInfoBox(fallbackDescription);

            ObjectConnection.GetAllReferencingObjects(m_CachedSnapshot, source, references);
            m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, TextContent.NativeSizeRowLabel, EditorUtility.FormatBytes(nativeSize), $"{nativeSize:N0} B");
            if (MemoryProfilerSettings.FeatureFlags.ShowFoundReferencesForNativeAllocations_2024_10)
                m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, TextContent.FoundReferencesRowLabel, references.Count.ToString(), TextContent.NativeAllocationFoundReferencesHint);

#if DEBUG_VALIDATION
            // really only useful when debugging the memory profiler
            m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameDebug, "Allocation Index", source.Index.ToString());
#endif
            if (MemoryProfilerSettings.EnableUnrootedAllocationBreakdown(m_CachedSnapshot)
                && rootId <= NativeRootReferenceEntriesCache.InvalidRootIndex)
            {
                var message = TextContent.UnrootedUnrootedAllocationsErrorBoxMessageInternalMode;
                if (!MemoryProfilerSettings.InternalMode)
                {
                    if (m_CachedSnapshot.MetaData?.UnityVersionEqualOrNewer(6000, 3) ?? false)
                        message = TextContent.UnrootedUnrootedAllocations_6000_3_ErrorBoxMessage;
                    else
                        message = TextContent.UnrootedUnrootedAllocationsErrorBoxMessage;
                }
                m_UI.AddInfoBox(SelectedItemDetailsPanel.GroupNameBasic, new InfoBox()
                {
                    IssueLevel = (InfoBox.IssueType)SnapshotIssuesModel.IssueLevel.Error,
                    Message = message,
                });
            }

            if (m_CachedSnapshot.NativeCallstackSymbols.Count > 0)
            {
                AddCallStacksInfoToUI(source);
            }
            // Give a hint to internal users or those with the potential to get call stacks,
            // but only if they didn't already get the info for Unrooted allocations
            else if (MemoryProfilerSettings.EnableUnrootedAllocationBreakdown(m_CachedSnapshot)
                && m_CachedSnapshot.NativeAllocations.RootReferenceId[source.Index] > 0)
            {
                m_UI.AddInfoBox(SelectedItemDetailsPanel.GroupNameBasic, new InfoBox()
                {
                    IssueLevel = (InfoBox.IssueType)SnapshotIssuesModel.IssueLevel.Info,
                    Message = TextContent.NativeAllocationInternalModeCallStacksInfoBoxMessage,
                });
            }
        }

        void AddCallStackActionButton(string text, Action onInteraction) =>
            m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameCallStacks, text, text, options: SelectedItemDynamicElementOptions.Button, onInteraction: onInteraction)
                ?.ReplaceableElement?.AddToClassList(SelectedItemDetailsPanel.CallStacksActionUssClass);

        void AddCallstacksExportAndTreeViewButtons(long rootReferenceId)
        {
            var exportJsonCallstacksButtonText = TextContent.ExportCallstacksJsonButton;
            AddCallStackActionButton(exportJsonCallstacksButtonText,
                onInteraction: () =>
                {
                    ExportUtility.WriteNativeRootCallstackInfoToJson(m_CachedSnapshot, rootReferenceId);
                });

            var exportJsonInvertedCallstacksButtonText = TextContent.ExportInvertedCallstacksJsonButton;
            AddCallStackActionButton(exportJsonInvertedCallstacksButtonText,
                onInteraction: () =>
                {
                    ExportUtility.WriteNativeRootCallstackInfoToJson(m_CachedSnapshot, rootReferenceId, invertedCallstacks: true);
                });

            var exportCsvCallstacksButtonText = TextContent.ExportCallstacksCsvButton;
            AddCallStackActionButton(exportCsvCallstacksButtonText,
                onInteraction: () =>
                {
                    ExportUtility.WriteNativeRootCallstackInfoToCsv(m_CachedSnapshot, rootReferenceId);
                });

            var exportCsvInvertedCallstacksButtonText = TextContent.ExportInvertedCallstacksCsvButton;
            AddCallStackActionButton(exportCsvInvertedCallstacksButtonText,
                onInteraction: () =>
                {
                    ExportUtility.WriteNativeRootCallstackInfoToCsv(m_CachedSnapshot, rootReferenceId, invertedCallstacks: true);
                });

            var openCallstacksButtonText = TextContent.OpenCallstacksTableButton;
            AddCallStackActionButton(openCallstacksButtonText,
                onInteraction: () =>
                {
                    ExportUtility.OpenCallstacksWindowForNativeRoot(m_CachedSnapshot, rootReferenceId);
                });

            var openInvertedCallstacksButtonText = TextContent.OpenInvertedCallstacksTableButton;
            AddCallStackActionButton(openInvertedCallstacksButtonText,
                onInteraction: () =>
                {
                    ExportUtility.OpenCallstacksWindowForNativeRoot(m_CachedSnapshot, rootReferenceId, invertedCallstacks: true);
                });
        }

        internal void HandleGfxResourceDetails(CachedSnapshot.SourceIndex source, string fallbackName, string fallbackDescription)
        {
            m_UI.SetItemName(fallbackName);
            var gfxSize = (long)m_CachedSnapshot.NativeGfxResourceReferences.GfxSize[source.Index];
            var rootId = (long)m_CachedSnapshot.NativeGfxResourceReferences.RootId[source.Index];
            var gfxResourceId = (long)m_CachedSnapshot.NativeGfxResourceReferences.GfxResourceId[source.Index];
            m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, TextContent.GraphicsSizeRowLabel, EditorUtility.FormatBytes(gfxSize), $"{gfxSize:N0} B");
            m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameAdvanced, TextContent.RootIdRowLabel, rootId.ToString());
            m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameAdvanced, TextContent.GfxResourceIdRowLabel, gfxResourceId.ToString());

            if (rootId <= 0)
            {
                m_UI.AddInfoBox(SelectedItemDetailsPanel.GroupNameBasic, new InfoBox()
                {
                    IssueLevel = (InfoBox.IssueType)SnapshotIssuesModel.IssueLevel.Error,
                    Message = TextContent.UnrootedGraphicsResourceErrorBoxMessage,
                });
            }
            else if (m_CachedSnapshot.NativeCallstackSymbols.Count > 0)
            {
                m_UI.AddInfoBox(SelectedItemDetailsPanel.GroupNameCallStacks, new InfoBox()
                {
                    IssueLevel = (InfoBox.IssueType)SnapshotIssuesModel.IssueLevel.Info,
                    Message = TextContent.GraphicsResourceWithSnapshotWithCallStacksInfoBoxMessage,
                });
                AddCallStacksInfoToUI(source);
            }
        }

        internal void HandleNativeRootReferenceDetails(CachedSnapshot.SourceIndex source, string fallbackName, string fallbackDescription, long childCount = -1)
        {
            m_UI.SetItemName(source);
            GetRootReferenceName(m_CachedSnapshot, source, out var areaName, out var objectName);

            if (!string.IsNullOrEmpty(areaName))
                m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, TextContent.AreaRowLabel, areaName);

            if (!string.IsNullOrEmpty(objectName))
                m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, TextContent.ObjectNameRowLabel, objectName);

            var accumultatedSize = (long)m_CachedSnapshot.NativeRootReferences.AccumulatedSize[source.Index];
            m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, TextContent.SizeRowLabel, EditorUtility.FormatBytes(accumultatedSize), $"{accumultatedSize:N0} B");

            if (m_CachedSnapshot.NativeCallstackSymbols.Count > 0)
            {
                var rootId = m_CachedSnapshot.NativeRootReferences.Id[source.Index];
                AddNativeSplitByMemlabelAsBasiceGroupSizeUILines(rootId, isLast: true);
            }
            if (childCount > 0)
                m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, TextContent.ChildCountRowLabel, childCount.ToString());

            if (MemoryProfilerSettings.FeatureFlags.EnableDynamicAllocationBreakdown_2024_10)
            {
                var listOfRootNames = MemoryProfilerSettings.AllocationRootsToSplit;
                var areaAndObjectName = AllocationRootNameUtility.Compose(areaName, objectName);
                var alreadySplit = false;
                var addButton = true;

                for (int i = 0; i < listOfRootNames.Length; i++)
                {
                    if (listOfRootNames[i] == areaAndObjectName)
                    {
                        alreadySplit = true;
                        break;
                    }
                }

                listOfRootNames = MemoryProfilerSettings.AlwaysSplitRootAllocations;
                for (int i = 0; i < listOfRootNames.Length; i++)
                {
                    if (listOfRootNames[i] == areaAndObjectName)
                    {
                        // No button for always split roots
                        addButton = false;
                        break;
                    }
                }

                if (addButton)
                    m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, "Rooted Allocations Display", // title is not shown
                        alreadySplit ? TextContent.HideAllocationListButton : TextContent.ListAllAllocationsButton,
                        tooltip:
                            alreadySplit ?
                            TextContent.NativeAllocationInternalModeDisambiguateAllocationsButtonTooltipHide :
                            TextContent.NativeAllocationInternalModeDisambiguateAllocationsButtonTooltipReveal,
                        SelectedItemDynamicElementOptions.Button, () =>
                        {
                            ToggleNativeRootReferenceToListForDisseminationOfAllocations(source, !alreadySplit);
                            // refresh the UI
                            m_UI.Clear();
                            HandleNativeRootReferenceDetails(source, fallbackName, fallbackDescription, childCount);
                        });
            }
        }

        static void GetRootReferenceName(CachedSnapshot snapshot, SourceIndex sourceIndex, out string areaName, out string objectName)
        {
            areaName = "";
            objectName = "";
            if (sourceIndex.Id != SourceIndex.SourceId.NativeRootReference)
                return;
            areaName = snapshot.NativeRootReferences.AreaName[sourceIndex.Index];
            objectName = snapshot.NativeRootReferences.ObjectName[sourceIndex.Index];
        }

        void ToggleNativeRootReferenceToListForDisseminationOfAllocations(CachedSnapshot.SourceIndex source, bool addToListToSplit)
        {
            var list = new List<string>(MemoryProfilerSettings.AllocationRootsToSplit);
            GetRootReferenceName(m_CachedSnapshot, source, out var areaName, out var objectName);
            var areaAndObjectName = AllocationRootNameUtility.Compose(areaName, objectName);
            if (addToListToSplit)
            {
                if (list.Contains(areaAndObjectName))
                    return; // Don't add it again
                list.Add(areaAndObjectName);
            }
            else
                list.Remove(areaAndObjectName);
            MemoryProfilerSettings.AllocationRootsToSplit = list.ToArray();
        }

        internal void HandleInvalidObjectDetails(UnifiedTypeAndName type, out string statusSummary)
        {
            statusSummary = TextContent.InvalidObjectLabel;
            m_UI.SetItemName(TextContent.InvalidObjectLabel);

            m_UI.AddInfoBox(SelectedItemDetailsPanel.GroupNameCallStacks, new InfoBox()
            {
                IssueLevel = (InfoBox.IssueType)SnapshotIssuesModel.IssueLevel.Info,
                Message = TextContent.InvalidObjectErrorBoxMessage,
            });
        }

        void AddMemoryImpactInfo(SourceIndex nativeIndex, SourceIndex managedIndex, SourceIndex.SourceId? selectedHalf)
        {
            if (!m_CachedSnapshot.RootAndImpactInfo.SuccessfullyBuilt)
            {
                AddMemoryImpactAvailabilityMessage();
                return;
            }

            if (nativeIndex.Valid && managedIndex.Valid)
            {
                // Both of these objects might own some impact of their counterpart so just adding their impacts
                // together would lead to double counting.
                AddUnityObjectMemoryImpactInfo(nativeIndex, managedIndex, selectedHalf);
            }
            else if (nativeIndex.Valid)
            {
                AddMemoryImpactInfo(nativeIndex);
            }
            else if (managedIndex.Valid)
            {
                AddMemoryImpactInfo(managedIndex);
            }
        }

        void AddUnityObjectMemoryImpactInfo(SourceIndex nativeIndex, SourceIndex managedIndex, SourceIndex.SourceId? selectedHalf)
        {
            var nativeLabel = TextContent.NativeObjectHeaderForImpactDifferentiator;
            var managedLabel = TextContent.ManagedShellHeaderForImpactDifferentiator;
            var rootAndImpactInfo = m_CachedSnapshot.RootAndImpactInfo;

            var first = nativeIndex;
            var firstLabel = nativeLabel;
            var second = managedIndex;
            var secondLabel = managedLabel;
            string hint = null;
            string secondRemark = null;
            switch (rootAndImpactInfo.GetExclusiveOwnership(in nativeIndex, in managedIndex))
            {
                case RootAndImpactInfo.ExclusiveOwnershipResult.FirstExclusivelyOwnsSecond:
                    hint = string.Format(TextContent.ExclusiveUnityObjectOwnershipFormat, nativeLabel, managedLabel);
                    second = default;
                    break;
                case RootAndImpactInfo.ExclusiveOwnershipResult.SecondExclusivelyOwnsFirst:
                    hint = string.Format(TextContent.ExclusiveUnityObjectOwnershipFormat, managedLabel, nativeLabel);
                    first = managedIndex;
                    firstLabel = managedLabel;
                    second = default;
                    break;
                case RootAndImpactInfo.ExclusiveOwnershipResult.NotExclusive:
                    if (TryDescribeReceivedShare(rootAndImpactInfo, selectedHalf, receiver: managedIndex, receiverLabel: managedLabel,
                        source: nativeIndex, sourceLabel: nativeLabel, out hint, out secondRemark))
                    {
                        (first, firstLabel, second, secondLabel) = (managedIndex, managedLabel, nativeIndex, nativeLabel);
                    }
                    else if (!TryDescribeReceivedShare(rootAndImpactInfo, selectedHalf, receiver: nativeIndex, receiverLabel: nativeLabel,
                        source: managedIndex, sourceLabel: managedLabel, out hint, out secondRemark))
                    {
                        hint = TextContent.NonExclusiveUnityObjectOwnershipLabel;
                    }
                    break;
            }

            if (hint != null)
            {
                m_UI.AddInfoBox(SelectedItemDetailsPanel.GroupNameImpact, new InfoBox
                {
                    IssueLevel = InfoBox.IssueType.Info,
                    Message = hint,
                });
            }

            AddMemoryImpactInfo(first, firstLabel, showImpactExplanation: true);
            if (!second.Valid)
                return;
            AddMemoryImpactInfo(second, secondLabel, showImpactExplanation: false);
            if (secondRemark != null)
            {
                m_UI.AddInfoBox(secondLabel, new InfoBox
                {
                    IssueLevel = InfoBox.IssueType.Info,
                    Message = secondRemark,
                });
            }
        }

        static bool TryDescribeReceivedShare(RootAndImpactInfo rootAndImpactInfo, SourceIndex.SourceId? selectedHalf, SourceIndex receiver, string receiverLabel, SourceIndex source, string sourceLabel,
            out string hint, out string sourceRemark)
        {
            hint = null;
            sourceRemark = null;
            if (!rootAndImpactInfo.TryGetReceivedShareOfImpact(in receiver, in source, out var share, out var otherReferrerCount))
                return false;
            // A sole referrer that references its counterpart would have been reported as exclusive ownership instead.
            if (otherReferrerCount == 0)
                return false;

            var sourceTotal = SourceIndexToRootAndImpactInfoMapper.GetNestedElement(in rootAndImpactInfo.Impact, source).TotalImpact;
            if (sourceTotal.SumUp().Committed == 0)
                return false;
            var format = selectedHalf == source.Id ? TextContent.NonExclusiveUnityObjectOwnershipShareFromSelectedHalfFormat
                : selectedHalf == receiver.Id ? TextContent.NonExclusiveUnityObjectOwnershipShareToSelectedHalfFormat
                : TextContent.NonExclusiveUnityObjectOwnershipShareFormat;
            var formattedTotal = EditorUtility.FormatBytes((long)sourceTotal.SumUp().Committed);
            var formattedShare = EditorUtility.FormatBytes((long)share.SumUp().Committed);
            hint = string.Format(format, sourceLabel, formattedTotal, otherReferrerCount + 1, receiverLabel, formattedShare);
            sourceRemark = string.Format(TextContent.NonExclusiveUnityObjectOwnershipShareSourceRemarkFormat, sourceLabel, formattedTotal, otherReferrerCount + 1, receiverLabel, formattedShare);
            return true;
        }

        void AddMemoryImpactAvailabilityMessage()
        {
            if (!m_CachedSnapshot.RootAndImpactInfo.SuccessfullyBuilt)
            {
                // If impact info wasn't built, it means we're on an older snapshot or the build failed.
                // Message that to the user.
                if (m_CachedSnapshot.HasSceneRootsAndAssetbundles)
                {
                    m_UI.AddInfoBox(SelectedItemDetailsPanel.GroupNameImpact, new InfoBox
                    {
                        IssueLevel = InfoBox.IssueType.Info,
                        Message = TextContent.AttributedImpactInfoNotAvailable
                    });
                }
                else
                {
                    m_UI.AddInfoBox(SelectedItemDetailsPanel.GroupNameImpact, new InfoBox
                    {
                        IssueLevel = InfoBox.IssueType.Info,
                        Message = TextContent.AttributedImpactInfoNotAvailableForOldSnapshots
                    });
                }
            }
        }

        void AddMemoryImpactInfo(SourceIndex index, string unityObjectPartDifferentiator = "", bool showImpactExplanation = true)
        {
            if (!m_CachedSnapshot.RootAndImpactInfo.SuccessfullyBuilt)
            {
                AddMemoryImpactAvailabilityMessage();
                return;
            }
            var impact =
                SourceIndexToRootAndImpactInfoMapper.GetNestedElement(in m_CachedSnapshot.RootAndImpactInfo.Impact,
                    index);

            var totalImpact = impact.TotalImpact;
            var totalSum = totalImpact.SumUp();
            var exclusiveSum = impact.Exclusive.SumUp();
            var sharedSum = impact.SharedProRata.SumUp();
            var groupName = SelectedItemDetailsPanel.GroupNameImpact;
            var addLineSpacing = false;
            if (totalSum.Committed > 0)
            {
                if (showImpactExplanation)
                    m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameImpact, TextContent.AttributedImpactInfoFoldoutTitle, TextContent.AttributedImpactInfo,
                        options: SelectedItemDynamicElementOptions.PlaceFirstInGroup | SelectedItemDynamicElementOptions.SubFoldout | SelectedItemDynamicElementOptions.SubFoldoutCollapsed | SelectedItemDynamicElementOptions.SubFoldoutPersistState | SelectedItemDynamicElementOptions.SubFoldoutSpaced,
                        documentationUrl: DocumentationUrls.MemoryImpactDocumentation);

                if (!string.IsNullOrEmpty(unityObjectPartDifferentiator))
                {
                    groupName = unityObjectPartDifferentiator;
                    m_UI.AddSubGroup(SelectedItemDetailsPanel.GroupNameImpact, groupName);
                }

                if (exclusiveSum.Committed > 0 && sharedSum.Committed > 0)
                {
                    AddMemoryImpactInfo(groupName, index, totalImpact, TextContent.TotalImpactRowLabel, TextContent.AttributedImpactTotalTooltip);
                    addLineSpacing = true;
                }
            }

            if (exclusiveSum.Committed > 0)
            {
                m_UI.AddDynamicElement(groupName, /*string.Empty,*/ $"{(addLineSpacing ? '\n' : "")}<b>{TextContent.ExclusivelyOwnedReferencedMemoryLabel}</b>", null, null, options: SelectedItemDynamicElementOptions.EnableRichText | SelectedItemDynamicElementOptions.ShowTitle);
                AddMemoryImpactInfo(groupName, index, impact.Exclusive, TextContent.OwnedImpactRowLabel, TextContent.AttributedImpactExclusiveTooltip);
                addLineSpacing = true;
            }

            if (sharedSum.Committed > 0)
            {
                m_UI.AddDynamicElement(groupName,  /*string.Empty,*/ $"{(addLineSpacing ? '\n' : "")}<b>{TextContent.SharedReferencedMemoryLabel}</b>", null, options: SelectedItemDynamicElementOptions.EnableRichText | SelectedItemDynamicElementOptions.ShowTitle);
                AddMemoryImpactInfo(groupName, index, impact.SharedProRata, TextContent.SharedImpactRowLabel, TextContent.AttributedImpactSharedTooltip);
            }
        }

        void AddMemoryImpactInfo(string groupName, SourceIndex index, NativeRootSize totalImpact, string summedImpactLabel = null, string tooltip = null)
        {
            summedImpactLabel ??= TextContent.TotalImpactRowLabel;
            tooltip ??= TextContent.AttributedImpactTotalTooltip;
            bool multipleSizesToDisplay = (totalImpact.NativeSize.Committed > 0 ? 1 : 0) + (totalImpact.GfxSize.Committed > 0 ? 1 : 0) + (totalImpact.ManagedSize.Committed > 0 ? 1 : 0) > 1;
            if (multipleSizesToDisplay)
            {
                var total = totalImpact.SumUp();
                AddImpactGroupSizeUILine(groupName, summedImpactLabel, total.Committed, total.Resident, tooltip);
            }
            if (totalImpact.NativeSize.Committed > 0)
            {
                var titleText = MultiValueListLabel(TextContent.NativeImpactRowLabel, multipleSizesToDisplay, isLast: !multipleSizesToDisplay);
                AddImpactGroupSizeUILine(groupName, titleText, totalImpact.NativeSize.Committed, totalImpact.NativeSize.Resident, tooltip);
            }

            if (totalImpact.ManagedSize.Committed > 0)
            {
                string titleText = MultiValueListLabel(TextContent.ManagedImpactRowLabel, hasMultiple: totalImpact.GfxSize.Committed > 0 || totalImpact.NativeSize.Committed > 0, isLast: totalImpact.GfxSize.Committed == 0);
                AddImpactGroupSizeUILine(groupName, titleText, totalImpact.ManagedSize.Committed, totalImpact.ManagedSize.Resident, tooltip);
            }

            if (totalImpact.GfxSize.Committed > 0)
            {
                var titleText = MultiValueListLabel(TextContent.GraphicsImpactRowLabel, multipleSizesToDisplay, isLast: true);
                AddImpactGroupSizeUILine(groupName, titleText, totalImpact.GfxSize.Committed, totalImpact.GfxSize.Resident, tooltip);
            }
        }

        void AddImpactGroupSizeUILine(string groupName, string description, ulong committed, ulong resident, string tooltipMessage = "")
        {
            m_UI.AddDynamicElement(groupName, description, EditorUtility.FormatBytes((long)committed),
                string.Format(TextContent.ImpactTooltipFormat, EditorUtility.FormatBytes((long)committed), committed, EditorUtility.FormatBytes((long)resident), resident, tooltipMessage));
        }

        static string MultiValueListLabel(string title, bool hasMultiple, bool isLast)
        {
            return (hasMultiple ? (isLast ? "└ " : "├ ") + title : title);
        }

        internal void HandlePureCSharpObjectDetails(UnifiedTypeAndName type)
        {
            // Pure C# Type Objects
            m_UI.SetItemName(m_CurrentSelectionObjectData, type);

            var managedObjectInfo = m_CurrentSelectionObjectData.GetManagedObject(m_CachedSnapshot);
            var managedSize = managedObjectInfo.Size;
            var precomputedStatus = m_CachedSnapshot.ObjectStatusComputation.GetStatus(
                new SourceIndex(SourceIndex.SourceId.ManagedObject, managedObjectInfo.ManagedObjectIndex));

            m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, TextContent.ManagedSizeRowLabel, EditorUtility.FormatBytes(managedSize), $"{managedSize:N0} B");
            if (m_CurrentSelectionObjectData.dataType == ObjectDataType.Array)
            {
                var arrayInfo = m_CurrentSelectionObjectData.GetArrayInfo(m_CachedSnapshot);
                m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, TextContent.LengthRowLabel, arrayInfo.Length.ToString());
                if (arrayInfo.Rank.Length > 1)
                {
                    m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, TextContent.RankRowLabel, m_CurrentSelectionObjectData.GenerateArrayDescription(m_CachedSnapshot, includeTypeName: false));
                    for (int i = 0; i < arrayInfo.Rank.Length; i++)
                    {
                        if (arrayInfo.Rank[i] == 0)
                        {
                            m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, TextContent.PotentialLogicFlawLabel, TextContent.PotentialLogicFlawContent);
                            break;
                        }
                    }
                }
            }
            else if (type.ManagedTypeIndex == m_CachedSnapshot.TypeDescriptions.ITypeString)
            {
                var str = StringTools.ReadFullStringOrGetPreview(managedObjectInfo, m_CachedSnapshot, out var fullLength, true);

                if (str != null)
                {
                    m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, TextContent.LengthRowLabel, fullLength.ToString());
                    m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, TextContent.StringValueRowLabel, $"{str}", options: SelectedItemDynamicElementOptions.PlaceFirstInGroup | SelectedItemDynamicElementOptions.SelectableLabel | SelectedItemDynamicElementOptions.ShowTitle);
                }
                else
                {
                    // String data is unavailable
                    m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, TextContent.StringValueRowLabel, TextContent.StringDataUnavailable, options: SelectedItemDynamicElementOptions.PlaceFirstInGroup | SelectedItemDynamicElementOptions.ShowTitle);
                }
            }
            AddMemoryImpactInfo(m_CurrentSelectionObjectData.GetSourceLink(m_CachedSnapshot));

            GetDetailedManagedReferenceCounts(managedObjectInfo.ManagedObjectIndex, -1, out var uniqueReferenceCount, out var _, out var _, out var repeatRefCount, out var nonUnityObjectGCHandleCount, out _);

            var refCount = k_UseUniqueRefCountInUI ? uniqueReferenceCount : managedObjectInfo.RefCount;

            m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, TextContent.ReferencedByRowLabel, refCount.ToString());

            if (!k_UseUniqueRefCountInUI && repeatRefCount > 0)
                m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, TextContent.RepeatReferencesLabel, repeatRefCount.ToString(), tooltip: TextContent.RepeatReferencesTooltip);

            if (nonUnityObjectGCHandleCount > 0)
                m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, TextContent.NonUnityObjectGCHandleReferencesLabel, nonUnityObjectGCHandleCount.ToString(), tooltip: TextContent.NonUnityObjectGCHandleReferencesTooltip);

            m_UI.SetManagedObjectInspector(m_CurrentSelectionObjectData);

            // GCHandles that do not belong to a Native Object increase the RefCount and adding an entry to the references list.
            // For older patch release versions of Unity there was a timing issue Native Objects could be changed between the moment where GCHandles
            // got reported and where the Native Objects got reported, meaning we would end up with a GCHandle that was technically supposed to belong to a
            // Native Object that since got destroyed. This would now be listed as a non-Native-Object reference in the references table and there is no way
            // to reasonably call that out as a potential bug in the captured runtime version (something that was previously attempted by checking
            // the (non-unique, non-GCHandle-including) references list count against the RefCount, and then reported as UnkownLivenessReasonStatus.
            switch (precomputedStatus)
            {
                case ObjectStatus.UsedByNativeCode:
                case ObjectStatus.GCHandleHeld:
                case ObjectStatus.LeakedShellHeldByGCHandle:
                    UpdateStatusForGCHandleHeldObjectWithoutNativeObject(managedObjectInfo.ManagedObjectIndex, false);
                    break;
                case ObjectStatus.ManagedObjectReferenced:
                    m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, k_StatusLabelText, TextContent.ReferencedManagedObjectStatus, TextContent.ReferencedManagedObjectHint);
                    m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameHelp, k_HintLabelText, TextContent.ReferencedManagedObjectHint, options: SelectedItemDynamicElementOptions.PlaceFirstInGroup | SelectedItemDynamicElementOptions.SelectableLabel);
                    break;
                case ObjectStatus.UnknownLiveness:
                    m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, k_StatusLabelText, TextContent.UnknownLivenessReasonStatus, TextContent.UnknownLivenessReasonHint);
                    m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameHelp, k_HintLabelText, TextContent.UnknownLivenessReasonHint, options: SelectedItemDynamicElementOptions.PlaceFirstInGroup | SelectedItemDynamicElementOptions.SelectableLabel);
                    break;
                default:
                    break;
            }

            var objectAddress = m_CurrentSelectionObjectData.GetObjectPointer(m_CachedSnapshot, false);
            m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameAdvanced, TextContent.ManagedAddressRowLabel, DetailFormatter.FormatPointer(objectAddress));
            m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameDebug, TextContent.ManagedIndexRowLabel, managedObjectInfo.ManagedObjectIndex.ToString());
        }

        void GetDetailedManagedReferenceCounts(long managedObjectIndex, long nativeObjectIndex, out long uniqueReferenceCount, out long uniqueManagedReferenceCount, out long uniqueNativeReferenceCount, out long repeatRefCount, out long nonUnityObjectGCHandleCount, out bool heldByGCHandle)
        {
            if (managedObjectIndex < 0)
            {
                uniqueManagedReferenceCount = 0;
                uniqueReferenceCount = uniqueNativeReferenceCount = nativeObjectIndex == NativeObjectEntriesCache.InvalidObjectIndex
                    ? 0
                    : m_CachedSnapshot.NativeObjects.RefCount[nativeObjectIndex];
                repeatRefCount = 0;
                nonUnityObjectGCHandleCount = 0;
                heldByGCHandle = false;
                return;
            }
            var uniqueReferences = new List<ObjectData>();
            ObjectConnection.GetAllReferencingObjects(m_CachedSnapshot,
                new SourceIndex(SourceIndex.SourceId.ManagedObject, managedObjectIndex), uniqueReferences, searchMode: ObjectConnection.UnityObjectReferencesSearchMode.TreatAsOneObject, ignoreRepeatedManagedReferences: true);
            var references = new List<ObjectData>();
            ObjectConnection.GetAllReferencingObjects(m_CachedSnapshot,
                new SourceIndex(SourceIndex.SourceId.ManagedObject, managedObjectIndex), references, searchMode: ObjectConnection.UnityObjectReferencesSearchMode.TreatAsOneObject, ignoreRepeatedManagedReferences: false);

            uniqueReferenceCount = uniqueReferences.Count;
            repeatRefCount = references.Count - uniqueReferenceCount;

            uniqueManagedReferenceCount = uniqueNativeReferenceCount = nonUnityObjectGCHandleCount = 0;
            for (int i = 0; i < uniqueReferenceCount; i++)
            {
                switch (uniqueReferences[i].dataType)
                {
                    case ObjectDataType.Value:
                    case ObjectDataType.Object:
                    case ObjectDataType.Array:
                    case ObjectDataType.BoxedValue:
                    case ObjectDataType.ReferenceObject:
                    case ObjectDataType.ReferenceArray:
                    case ObjectDataType.Type:
                        ++uniqueManagedReferenceCount;
                        break;
                    case ObjectDataType.NativeObject:
                        ++uniqueNativeReferenceCount;
                        break;
                    case ObjectDataType.GCHandle:
                        ++nonUnityObjectGCHandleCount;
                        break;
                    case ObjectDataType.Unknown:
                    case ObjectDataType.NativeAllocation:
                    default:
                        throw new NotImplementedException();
                }
            }
            // The first indices are reserved for objects held by GCHandles (see ManagedData.IsGCHandleTarget).
            heldByGCHandle = m_CachedSnapshot.CrawledData.IsGCHandleTarget(managedObjectIndex, m_CachedSnapshot.GcHandles.UniqueCount);
        }

        private void AddBasicGroupSizeUILine(string description, ulong value, string tooltipMessage = "")
        {
            m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, description, EditorUtility.FormatBytes((long)value), $"{value:N0} B{(string.IsNullOrEmpty(tooltipMessage) ? "" : "\n")}{tooltipMessage}");
        }

        [MethodImpl(MethodImplementationHelper.AggressiveInlining)]
        private void AddBasicGroupSizeUILine(string description, MemorySize memSize) => AddBasicGroupSizeUILine(description, memSize.Committed, memSize.Resident);
        private void AddBasicGroupSizeUILine(string description, ulong allocated, ulong resident)
        {
            m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, description,
                EditorUtility.FormatBytes((long)allocated),
                string.Format(TextContent.SizeTooltipFormat,
                    EditorUtility.FormatBytes((long)allocated), allocated,
                    EditorUtility.FormatBytes((long)resident), resident));
        }

        void AddNativeSplitByMemlabelAsBasiceGroupSizeUILines(long rootId, bool isLast)
        {
            var sizeByMemLabel = new Dictionary<SourceIndex, ulong>();

            for (long i = 0; i < m_CachedSnapshot.NativeAllocations.RootReferenceId.Count; i++)
            {
                if (m_CachedSnapshot.NativeAllocations.RootReferenceId[i] == rootId)
                {
                    var siteId = m_CachedSnapshot.NativeAllocations.AllocationSiteId[i];
                    var memLabelIndex = m_CachedSnapshot.NativeAllocationSites.GetMemLabel(siteId);
                    var size = m_CachedSnapshot.NativeAllocations.Size[i];
                    if (!sizeByMemLabel.TryAdd(memLabelIndex, size))
                        sizeByMemLabel[memLabelIndex] += size;
                }
            }
            const string kPrefixWithFollowingSizeEntry = "│ ";
            const string kPrefixWithoutFollowingSizeEntry = "";
            var prefix = isLast ? kPrefixWithoutFollowingSizeEntry : kPrefixWithFollowingSizeEntry;
            var sizeOrderedList = new List<KeyValuePair<SourceIndex, ulong>>(sizeByMemLabel);
            sizeOrderedList.Sort((a, b) => b.Value.CompareTo(a.Value));
            var count = sizeOrderedList.Count;
            for (int i = 0; i < count; i++)
            {
                var index = sizeOrderedList[i].Key;
                var size = sizeOrderedList[i].Value;
                var memLabel = index.GetName(m_CachedSnapshot);
                var titleText = MultiValueListLabel(memLabel, true, isLast: i == count - 1);
                AddBasicGroupSizeUILine(prefix + titleText, size, string.Format(TextContent.PerMemLabelTooltipFormat, memLabel));
            }
        }

        internal void HandleUnityObjectDetails(UnifiedUnityObjectInfo selectedUnityObject, CachedSnapshot.SourceIndex.SourceId? rowHalf = null)
        {
            m_UI.SetItemName(selectedUnityObject, rowHalf);
            NativeRootSize rootSize = default;
            if (selectedUnityObject.HasNativeSide)
            {
                var rootId = m_CachedSnapshot.NativeObjects.RootReferenceId[selectedUnityObject.NativeObjectIndex];
                var mappedIndex = m_CachedSnapshot.ProcessedNativeRoots.RootIdToMappedIndex(rootId);
                rootSize = m_CachedSnapshot.ProcessedNativeRoots.Data[mappedIndex].AccumulatedRootSizes;
            }

            var precomputedStatus = selectedUnityObject.HasNativeSide
                ? m_CachedSnapshot.ObjectStatusComputation.GetStatus(
                    new SourceIndex(SourceIndex.SourceId.NativeObject, selectedUnityObject.NativeObjectIndex))
                : ObjectStatus.None;

            var nativeSize = rootSize.NativeSize;

            var managedSize = rootSize.ManagedSize;
            if (selectedUnityObject.HasManagedSide && !selectedUnityObject.HasNativeSide)
                managedSize = new MemorySize((ulong)selectedUnityObject.ManagedSize, (ulong)selectedUnityObject.ManagedSize);
            if (selectedUnityObject.HasManagedSide && rootSize.ManagedSize.Committed > 0
                && rootSize.ManagedSize.Committed != (ulong)selectedUnityObject.ManagedSize)
            {
                // The object's own ManagedSize (calculated based on the type size and potential array value/char count)
                // should match the rootSize.ManagedSize.Committed value which is based on the Memory Entries Map.
                // If they don't match, it means there is some inconsistency in the snapshot data or processing that should be examined.
                m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, TextContent.BugRowLabel,
                    string.Format(TextContent.ManagedSizeMismatchMessage,
                        EditorUtility.FormatBytes(selectedUnityObject.ManagedSize),
                        EditorUtility.FormatBytes((long)rootSize.ManagedSize.Committed)));
            }

            var graphicsSize = rootSize.GfxSize;

            bool multipleSizesToDisplay = (nativeSize.Committed > 0 ? 1 : 0) + (graphicsSize.Committed > 0 ? 1 : 0) + (managedSize.Committed > 0 ? 1 : 0) > 1;
            var total = nativeSize;

            if (multipleSizesToDisplay)
            {
                total += managedSize + graphicsSize;
                AddBasicGroupSizeUILine(TextContent.TotalAllocatedRowLabel, total.Committed);
            }

            if (nativeSize.Committed > 0)
            {
                var multipleTopLevelSizesToDisplay = multipleSizesToDisplay;
                if (m_CachedSnapshot.NativeCallstackSymbols.Count > 0 && MemoryProfilerSettings.InternalMode)
                    multipleSizesToDisplay = true;
                var titleText = MultiValueListLabel(TextContent.NativeSizeRowLabel, multipleTopLevelSizesToDisplay, isLast: !multipleSizesToDisplay);
                AddBasicGroupSizeUILine(titleText, nativeSize);

                if (m_CachedSnapshot.NativeCallstackSymbols.Count > 0 && MemoryProfilerSettings.InternalMode)
                {
                    var rootId = m_CachedSnapshot.NativeObjects.RootReferenceId[selectedUnityObject.NativeObjectIndex];
                    AddNativeSplitByMemlabelAsBasiceGroupSizeUILines(rootId, isLast: !multipleTopLevelSizesToDisplay);
                }
            }

            if (selectedUnityObject.HasManagedSide)
            {
                string titleText = MultiValueListLabel(TextContent.ManagedSizeRowLabel, hasMultiple: graphicsSize.Committed > 0 || nativeSize.Committed > 0, isLast: graphicsSize.Committed == 0);
                AddBasicGroupSizeUILine(titleText, managedSize);
            }

            if (graphicsSize.Committed > 0)
            {
                var titleText = MultiValueListLabel(TextContent.GraphicsSizeRowLabel, multipleSizesToDisplay, isLast: true);
                AddBasicGroupSizeUILine(titleText, graphicsSize);
            }

            if (total.Resident > 0)
            {
                AddBasicGroupSizeUILine(TextContent.TotalResidentSizeRowLabel, total.Resident);
            }

            if (selectedUnityObject.HasNativeSide)
            {
                m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, TextContent.RuntimeEstimationRowLabel,
                    $"{EditorUtility.FormatBytes((long)selectedUnityObject.NativeSize)}",
                    $"{selectedUnityObject.NativeSize:N0} B\n\n{TextContent.RuntimeEstimationTooltip}");
            }

            AddMemoryImpactInfo(selectedUnityObject.HasNativeSide ? new SourceIndex(SourceIndex.SourceId.NativeObject, selectedUnityObject.NativeObjectIndex) : default,
                selectedUnityObject.HasManagedSide ? new SourceIndex(SourceIndex.SourceId.ManagedObject, selectedUnityObject.ManagedObjectIndex) : default,
                rowHalf);

            GetDetailedManagedReferenceCounts(selectedUnityObject.ManagedObjectIndex, selectedUnityObject.NativeObjectIndex, out var uniqueReferenceCount, out var uniqueManagedReferenceCount, out var uniqueNativeReferenceCount, out var repeatRefCount, out var nonUnityObjectGCHandleCount, out _);

            var refCount = k_UseUniqueRefCountInUI ? uniqueReferenceCount : selectedUnityObject.TotalRefCount;
            var nativeRefCount = k_UseUniqueRefCountInUI ? uniqueNativeReferenceCount : selectedUnityObject.NativeRefCount;
            var managedRefCount = k_UseUniqueRefCountInUI ? uniqueManagedReferenceCount : selectedUnityObject.ManagedRefCount;

            var refCountExtra = (selectedUnityObject.IsFullUnityObject && selectedUnityObject.TotalRefCount > 0) ? string.Format(TextContent.NativeAndManagedRefCountFormat, nativeRefCount, managedRefCount) : string.Empty;
            m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, TextContent.ReferencedByRowLabel, $"{refCount} {refCountExtra}{(selectedUnityObject.IsFullUnityObject ? TextContent.SelfReferencesSuffix : "")}");

            if (!k_UseUniqueRefCountInUI && repeatRefCount > 0)
                m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, TextContent.RepeatReferencesLabel, repeatRefCount.ToString(), tooltip: TextContent.RepeatReferencesTooltip);

            if (nonUnityObjectGCHandleCount > 0)
                m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, TextContent.NonUnityObjectGCHandleReferencesLabel, nonUnityObjectGCHandleCount.ToString(), tooltip: TextContent.NonUnityObjectGCHandleReferencesTooltip);

            if (selectedUnityObject.IsFullUnityObject && !selectedUnityObject.ManagedObjectData.IsValid)
            {
                m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, TextContent.BugRowLabel, TextContent.InvalidManagedObjectAssociationMessage);
            }

            if (selectedUnityObject.HasNativeSide && MetaDataHelpers.GenerateMetaDataString(m_CachedSnapshot, selectedUnityObject.NativeObjectIndex, out var metaData))
            {
                foreach (var tuple in metaData)
                {
                    if (tuple.Item1 == "Warning")
                    {
                        var infoBox = new InfoBox();
                        infoBox.IssueLevel = (InfoBox.IssueType)SnapshotIssuesModel.IssueLevel.Warning;
                        infoBox.Message = tuple.Item2;
                        m_UI.AddInfoBox(SelectedItemDetailsPanel.GroupNameMetaData, infoBox);
                    }
                    else
                    {
                        m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameMetaData, tuple.Item1, tuple.Item2, "");
                    }
                }
            }

            // Debug info
            var instanceIdLabel = m_CachedSnapshot.MetaData.UnityVersionEqualOrNewer(6000, 3, 0) ? TextContent.EntityIdRowLabel : TextContent.InstanceIdRowLabel;
            if (selectedUnityObject.HasNativeSide) m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameAdvanced, instanceIdLabel, selectedUnityObject.EntityId.ToString());
            if (selectedUnityObject.HasNativeSide)
            {
                var flagsLabel = "";
                var flagsTooltip = "";
                var hideFlagsLabel = "";
                var hideFlagsTooltip = "";
                PathsToRoot.PathsToRootDetailTreeViewItem.GetObjectFlagsStrings(selectedUnityObject.NativeObjectData, m_CachedSnapshot,
                    ref flagsLabel, ref flagsTooltip,
                    ref hideFlagsLabel, ref hideFlagsTooltip, false);
                if (string.IsNullOrEmpty(flagsLabel))
                    flagsLabel = TextContent.NoneLabel;
                m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameAdvanced, TextContent.FlagsRowLabel, flagsLabel, flagsTooltip);
                if (string.IsNullOrEmpty(hideFlagsLabel))
                    hideFlagsLabel = TextContent.NoneLabel;
                m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameAdvanced, TextContent.HideFlagsRowLabel, hideFlagsLabel, hideFlagsTooltip);
            }

            if (selectedUnityObject.HasNativeSide) m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameAdvanced, TextContent.NativeAddressRowLabel, DetailFormatter.FormatPointer(selectedUnityObject.NativeObjectData.GetObjectPointer(m_CachedSnapshot, false)));
            if (selectedUnityObject.HasManagedSide) m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameAdvanced, TextContent.ManagedAddressRowLabel, DetailFormatter.FormatPointer(selectedUnityObject.ManagedObjectData.GetObjectPointer(m_CachedSnapshot, false)));

            if (selectedUnityObject.HasNativeSide) m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameDebug, TextContent.NativeIndexRowLabel, selectedUnityObject.NativeObjectData.nativeObjectIndex.ToString());
            if (selectedUnityObject.HasManagedSide) m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameDebug, TextContent.ManagedIndexRowLabel, selectedUnityObject.ManagedObjectData.GetManagedObjectIndex(m_CachedSnapshot).ToString());

            UpdateStatusAndHint(selectedUnityObject, precomputedStatus);

            if (selectedUnityObject.IsFullUnityObject)
                m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameHelp, TextContent.SelfReferencesRowLabel, TextContent.SelfReferencesHint
                    + (selectedUnityObject.TotalRefCount == 0 ? " " + TextContent.SelfReferencesOnlyConnectionHint : ""));

            if (selectedUnityObject.HasManagedSide)
            {
                m_UI.SetManagedObjectInspector(selectedUnityObject.ManagedObjectData);
            }
            if (selectedUnityObject.HasNativeSide && m_CachedSnapshot.NativeCallstackSymbols.Count > 0)
                AddCallStacksInfoToUI(new SourceIndex(SourceIndex.SourceId.NativeObject, selectedUnityObject.NativeObjectIndex));
        }

        void AddCallStacksInfoToUI(SourceIndex sourceIndex, CallstackGroupViewState callstackViewState = null)
        {
            var rootId = sourceIndex.Id switch
            {
                SourceIndex.SourceId.NativeObject => m_CachedSnapshot.NativeObjects.RootReferenceId[sourceIndex.Index],
                SourceIndex.SourceId.NativeAllocation => m_CachedSnapshot.NativeAllocations.RootReferenceId[sourceIndex.Index],
                SourceIndex.SourceId.GfxResource => m_CachedSnapshot.NativeGfxResourceReferences.RootId[sourceIndex.Index],
                SourceIndex.SourceId.NativeRootReference => sourceIndex.Index,
                _ => throw new NotImplementedException()
            };

            CancelCallStackBuildIfRunning();
            var generation = ++m_CallStackBuildGeneration;

            // Read EditorPrefs-backed settings and any other main-thread-only values before handing off to the background task.
            var textOptions = new CallStackTextOptions(
                clickable: MemoryProfilerSettings.ClickableCallStacks,
                simplify: !MemoryProfilerSettings.AddressInCallStacks,
                isProSkin: EditorGUIUtility.isProSkin,
                showAddresses: MemoryProfilerSettings.ShowAllocationAddressesInCallStacks);

            // The lazy symbol read completion is not thread-safe, so finish it on the main thread before the worker reads it.
            m_CachedSnapshot.NativeAllocationSites.CompleteAsyncReadOperations();

            void ShowResult(List<CallStackDisplayInfo> callStackTexts, long allocationCount, DynamicReplacableElement loadingPlaceholder)
            {
                if (callStackTexts.Count == 0)
                {
                    m_UI.ClearGroup(SelectedItemDetailsPanel.GroupNameCallStacks);
                    return;
                }
                if (callstackViewState != null)
                {
                    callstackViewState.Texts = callStackTexts;
                    callstackViewState.Source = sourceIndex;
                    UpdateCallStacksGroupInPlace(callstackViewState);
                }
                else
                    PopulateCallStacksGroup(loadingPlaceholder, sourceIndex, rootId, callStackTexts, allocationCount);
            }

            if (m_CachedSnapshot.NativeAllocations.Count <= MaxAllocationCountToBuildCallStacksSynchronously)
            {
                (List<CallStackDisplayInfo>, long) result;
                try
                {
                    result = BuildCallStackTextsBackground(sourceIndex, CancellationToken.None, textOptions);
                }
                catch (Exception e)
                {
                    UnityEngine.Debug.LogException(e);
                    return;
                }
                ShowResult(result.Item1, result.Item2, null);
                return;
            }

            var cts = m_CallStackBuildCancellation = new CancellationTokenSource();
            var token = cts.Token;

            DynamicReplacableElement placeHolder = null;
            // A toggle rebuild keeps the old content visible while the async task runs
            var isToggleRebuild = callstackViewState != null;
            if (!isToggleRebuild)
            {
                placeHolder = m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameCallStacks,
                    TextContent.ProcessingCallStacksLabel, null,
                    options: SelectedItemDynamicElementOptions.LoadingIndicator);
            }

            var mainThreadScheduler = TaskScheduler.FromCurrentSynchronizationContext();
            var workerTask = Task.Run(() => BuildCallStackTextsBackground(sourceIndex, token, textOptions), token);
            m_CallstackWorkerTask = workerTask;
            workerTask.ContinueWith(task =>
                {
                    if (ReferenceEquals(m_CallStackBuildCancellation, cts))
                        m_CallStackBuildCancellation = null;
                    cts.Dispose();
                    if (ReferenceEquals(m_CallstackWorkerTask, workerTask))
                        m_CallstackWorkerTask = null;

                    if (token.IsCancellationRequested || generation != m_CallStackBuildGeneration)
                        return;

                    if (task.IsFaulted)
                    {
                        UnityEngine.Debug.LogException(task.Exception.GetBaseException());
                        if (placeHolder != null)
                            m_UI.ReplaceDynamicElement(placeHolder, TextContent.BugRowLabel, task.Exception.ToString());
                        return;
                    }

                    var (callStackTexts, allocationCount) = task.Result;
                    ShowResult(callStackTexts, allocationCount, placeHolder);
                }, CancellationToken.None, TaskContinuationOptions.None, mainThreadScheduler);
        }

        (List<CallStackDisplayInfo>, long) BuildCallStackTextsBackground(SourceIndex sourceIndex, CancellationToken token, CallStackTextOptions textOptions)
        {
            var callStacks = new SiteIdToCallstackIndex(k_AssumedDefaultCallstackCount, Collections.Allocator.Persistent);
            var callstackCount = 0L;
            var allocationCount = 0L;
            try
            {
                BuildCallStackInfo(
                    out var callStackTexts, ref allocationCount, token, ref callstackCount, ref callStacks,
                    sourceIndex, textOptions);

                if (!token.IsCancellationRequested)
                {
                    callStackTexts.Sort((a, b) =>
                    {
                        var bySize = b.TotalAccumulatedSize.CompareTo(a.TotalAccumulatedSize);
                        return bySize != 0 ? bySize : a.SiteIndex.CompareTo(b.SiteIndex);
                    });
                    token.ThrowIfCancellationRequested();
                }
                return (callStackTexts, allocationCount);
            }
            finally
            {
                callStacks.Dispose();
            }
        }

        void UpdateCallStacksGroupInPlace(CallstackGroupViewState viewState)
        {
            var contentBuilder = new StringBuilder();
            Debug.Assert(viewState != null);
            Debug.Assert(viewState.FoldoutElements != null);
            Debug.Assert(viewState.Texts != null);
            Debug.Assert(viewState.Texts.Count >= viewState.FoldoutElements.Count);
            // There could be less callstacks in the UI than texts generated
            var count = Math.Min(viewState.Texts.Count, viewState.FoldoutElements.Count);
            for (int i = 0; i < count; i++)
            {
                var info = EnsureCallStackText(viewState.Texts, i);
                contentBuilder.Clear();
                info.AppendRegionAndCallstackInfo(contentBuilder);
                var callStackIndex = i;
                var options = CallStackFoldoutOptions(expanded: m_UI.IsSubFoldoutExpanded(viewState.FoldoutElements[i]));
                viewState.FoldoutElements[i] = m_UI.ReplaceDynamicElement(viewState.FoldoutElements[i], info.Title, contentBuilder.ToString(), options: options,
                    onCopy: () => CopyCallStacksToClipboard(viewState.Source, callStackIndex), copyTooltip: TextContent.CopySingleCallStackTooltip,
                    subFoldoutSummary: info.SummaryLabelContent);
                if (info.FileLinkHashes != null)
                    foreach (var link in info.FileLinkHashes)
                        m_UI.AddLinkHashToLinkText(link.Key, link.Value);
            }
        }

        static SelectedItemDynamicElementOptions CallStackFoldoutOptions(bool expanded) =>
            SelectedItemDynamicElementOptions.SubFoldout |
            (expanded ? 0 : SelectedItemDynamicElementOptions.SubFoldoutCollapsed) |
            // TextField (which enables Selectable Label) does not properly support rich text, so these options are mutually exclusive
            (MemoryProfilerSettings.ClickableCallStacks ? SelectedItemDynamicElementOptions.EnableRichText : SelectedItemDynamicElementOptions.SelectableLabel);

        internal static void AppendRegionLine(StringBuilder sb, RegionAllocationInfo r)
        {
            sb.AppendFormat(r.AllocationCount == 1 ? TextContent.SingleAllocationInRegionFormat : TextContent.MultipleAllocationsInRegionFormat,
                r.RegionName, r.AllocationCount, DetailFormatter.FormatPointer(r.FirstAddress));
            sb.Append('\n');
            if (r.AdditionalAddresses != null)
            {
                foreach (var addr in r.AdditionalAddresses)
                {
                    sb.AppendFormat(TextContent.AdditionalAllocationAddressFormat, DetailFormatter.FormatPointer(addr));
                    sb.Append('\n');
                }
            }
        }

        void PopulateCallStacksGroup(DynamicReplacableElement loadingPlaceholder, SourceIndex sourceIndex, long rootId, List<CallStackDisplayInfo> callStackTexts, long allocationCount)
        {
            void CopyToClipboard() => CopyCallStacksToClipboard(sourceIndex);
            var callstackViewState = new CallstackGroupViewState
            {
                Source = sourceIndex,
                FoldoutElements = new List<DynamicReplacableElement>(callStackTexts.Count),
                Texts = callStackTexts
            };

            var allocationsRow = loadingPlaceholder != null
                ? m_UI.ReplaceDynamicElement(loadingPlaceholder, TextContent.AllocationsCountRowLabel, allocationCount.ToString())
                : m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameCallStacks, TextContent.AllocationsCountRowLabel, allocationCount.ToString());
            var callStacksRow = m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameCallStacks, TextContent.CallStacksRowLabel, callStackTexts.Count.ToString());
            (callStacksRow ?? allocationsRow)?.ReplaceableElement?.AddToClassList(SelectedItemDetailsPanel.CallStacksSummaryEndUssClass);

            var callstackCountToDisplay = AddCallStacksInfoToUI(sourceIndex, callStackTexts, 0, 2, null, callstackViewState.FoldoutElements);
            var showAllButtonAdded = false;
            var furthercallstackCount = callStackTexts.Count - callstackCountToDisplay;
            if (furthercallstackCount > 0)
            {
                var showMoreText = string.Format(TextContent.ShowMoreCallStacksButtonFormat, callStackTexts.Count);
                var replaceableButton = new DynamicReplacableElement(null, SelectedItemDetailsPanel.GroupNameCallStacks);
                var createdButton = m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameCallStacks, showMoreText, showMoreText,
                    options: SelectedItemDynamicElementOptions.Button, onInteraction: () =>
                    {
                        // Use m_Texts (field) so toggle rebuilds automatically pick up regenerated content.
                        var nextStart = callstackViewState.FoldoutElements.Count;
                        var remaining = callstackViewState.Texts.Count - nextStart;
                        if (remaining > 0)
                            AddCallStacksInfoToUI(sourceIndex, callstackViewState.Texts, nextStart, remaining, replaceableButton, callstackViewState.FoldoutElements);
                    });
                // The lambda above needs the button to be definitely assigned, so the element is assigned after creation.
                // AddDynamicElement returns null for filtered groups; GroupNameCallStacks never is, so the null case is harmless.
                replaceableButton.ReplaceableElement = createdButton?.ReplaceableElement;
                createdButton?.ReplaceableElement?.AddToClassList(SelectedItemDetailsPanel.CallStacksActionUssClass);
                showAllButtonAdded = true;
            }

            var copyButtonText = string.Format(TextContent.CopyCallStackButtonFormat, callStackTexts.Count);
            var copyButtonTooltip = string.Format(TextContent.CopyCallStacksTooltipFormat, callStackTexts.Count);
            var copyButton = m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameCallStacks, copyButtonText, copyButtonText, copyButtonTooltip,
                SelectedItemDynamicElementOptions.Button, CopyToClipboard);
            copyButton?.ReplaceableElement?.AddToClassList(SelectedItemDetailsPanel.CallStacksActionUssClass);
            if (!showAllButtonAdded)
                copyButton?.ReplaceableElement?.AddToClassList(SelectedItemDetailsPanel.CallStacksActionAfterCallStacksUssClass);

            if (MemoryProfilerSettings.InternalMode && ExportUtility.LoadCallstackMappingProviderConfig != null)
                AddCallstacksExportAndTreeViewButtons(rootId);

            const string optionsGroup = SelectedItemDetailsPanel.GroupNameCallStackOptions;
            m_UI.AddSubGroup(SelectedItemDetailsPanel.GroupNameCallStacks, optionsGroup, expandedByDefault: false, populateOnFirstExpand: () =>
            {
                m_UI.AddDynamicElement(optionsGroup, TextContent.ClickableCallStacksToggle, TextContent.ClickableCallStacksToggle,
                    TextContent.ClickableCallStacksTooltip,
                    SelectedItemDynamicElementOptions.Toggle | (MemoryProfilerSettings.ClickableCallStacks ? SelectedItemDynamicElementOptions.ToggleOn : 0), () =>
                    {
                        MemoryProfilerSettings.ClickableCallStacks = !MemoryProfilerSettings.ClickableCallStacks;
                        AddCallStacksInfoToUI(sourceIndex, callstackViewState);
                    });

                m_UI.AddDynamicElement(optionsGroup, TextContent.ShowAddressInCallStacksToggle, TextContent.ShowAddressInCallStacksToggle,
                    TextContent.ShowAddressInCallStacksTooltip,
                    SelectedItemDynamicElementOptions.Toggle | (MemoryProfilerSettings.AddressInCallStacks ? SelectedItemDynamicElementOptions.ToggleOn : 0), () =>
                    {
                        MemoryProfilerSettings.AddressInCallStacks = !MemoryProfilerSettings.AddressInCallStacks;
                        AddCallStacksInfoToUI(sourceIndex, callstackViewState);
                    });

                m_UI.AddDynamicElement(optionsGroup, TextContent.ShowAllocationAddressesInCallStacksToggle, TextContent.ShowAllocationAddressesInCallStacksToggle,
                    TextContent.ShowAllocationAddressesInCallStacksTooltip,
                    SelectedItemDynamicElementOptions.Toggle | (MemoryProfilerSettings.ShowAllocationAddressesInCallStacks ? SelectedItemDynamicElementOptions.ToggleOn : 0), () =>
                    {
                        MemoryProfilerSettings.ShowAllocationAddressesInCallStacks = !MemoryProfilerSettings.ShowAllocationAddressesInCallStacks;
                        AddCallStacksInfoToUI(sourceIndex, callstackViewState);
                    });
            });
        }

        /// <summary>
        /// Builds the readable text of a call stack on first use, as that is by far the most expensive part of it
        /// and only the call stacks that are shown or copied need it.
        /// When <see cref="CallStackTextOptions.Clickable"/> is set this also populates <see cref="CallStackDisplayInfo.FileLinkHashes"/>,
        /// which callers that show the text must pass to <see cref="SelectedItemDetailsPanel.AddLinkHashToLinkText"/> on the main thread.
        /// </summary>
        CallStackDisplayInfo EnsureCallStackText(List<CallStackDisplayInfo> callStackTexts, int index)
        {
            var info = callStackTexts[index];
            info.Title ??= m_CachedSnapshot.NativeAllocationSites.GetFirstNonAllocatorFrameName(m_CachedSnapshot.NativeCallstackSymbols, info.SiteIndex)
                ?? info.MemLabel;
            if (info.CallStackText != null)
            {
                callStackTexts[index] = info;
                return info;
            }
            var callstack = m_CachedSnapshot.NativeAllocationSites.GetReadableCallstack(
                m_CachedSnapshot.NativeMemoryLabels, m_CachedSnapshot.NativeCallstackSymbols,
                info.SiteIndex, simplifyCallStacks: info.TextOptions.Simplify, clickableCallStacks: info.TextOptions.Clickable, isProSkin: info.TextOptions.IsProSkin);
            info.CallStackText = $"\n\n{callstack.Callstack}";
            info.FileLinkHashes = callstack.FileLinkHashToFileName;
            callStackTexts[index] = info;
            return info;
        }

        void CopyCallStacksToClipboard(SourceIndex sourceIndex, int onlyCallStackIndex = -1) =>
            EditorGUIUtility.systemCopyBuffer = BuildCallStacksCopyText(sourceIndex, onlyCallStackIndex);

        internal string BuildCallStacksCopyText(SourceIndex sourceIndex, int onlyCallStackIndex = -1)
        {
            var (copyTexts, _) = BuildCallStackTextsBackground(sourceIndex, CancellationToken.None,
                new CallStackTextOptions(clickable: false, simplify: false, isProSkin: EditorGUIUtility.isProSkin,
                    showAddresses: MemoryProfilerSettings.ShowAllocationAddressesInCallStacks));
            var sb = new StringBuilder();
            for (int i = 0; i < copyTexts.Count; i++)
            {
                if (onlyCallStackIndex >= 0 && i != onlyCallStackIndex)
                    continue;
                var info = EnsureCallStackText(copyTexts, i);
                // Add Markdown style headers for better readability when pasting into tools that support it
                sb.Append("## ");
                sb.AppendFormat(TextContent.CallStackTitleWithSummaryFormat, info.Title, info.SummaryLabelContent);
                sb.AppendLine();
                info.AppendRegionAndCallstackInfo(sb);
                sb.Append("\n\n");
            }
            return sb.ToString();
        }

        int AddCallStacksInfoToUI(SourceIndex sourceIndex, List<CallStackDisplayInfo> callStackTexts, int firstCallstackIndexToAdd, int maxCountToAdd, DynamicReplacableElement replacementElement = null, List<DynamicReplacableElement> collectedElements = null)
        {
            var callstackCountToDisplay = Math.Min(callStackTexts.Count - firstCallstackIndexToAdd, maxCountToAdd);
            var contentBuilder = new StringBuilder();
            var insertionIndex = -1;
            for (int i = firstCallstackIndexToAdd; i < firstCallstackIndexToAdd + callstackCountToDisplay; i++)
            {
                contentBuilder.Clear();
                var info = EnsureCallStackText(callStackTexts, i);
                var title = info.Title;
                info.AppendRegionAndCallstackInfo(contentBuilder);
                var content = contentBuilder.ToString();
                var options = CallStackFoldoutOptions(expanded: false);
                var callStackIndex = i;
                void CopySingle() => CopyCallStacksToClipboard(sourceIndex, callStackIndex);
                DynamicReplacableElement addedElement;
                if (replacementElement == null || replacementElement.ReplaceableElement == null)
                    addedElement = m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameCallStacks, title, content, options: options,
                        insertionIndex: insertionIndex, onCopy: CopySingle, copyTooltip: TextContent.CopySingleCallStackTooltip,
                        subFoldoutSummary: info.SummaryLabelContent);
                else
                {
                    addedElement = m_UI.ReplaceDynamicElement(replacementElement, title, content, options: options,
                        onCopy: CopySingle, copyTooltip: TextContent.CopySingleCallStackTooltip, subFoldoutSummary: info.SummaryLabelContent);
                    replacementElement = null; // only replace the first time, then start adding normally
                }
                // Further call stacks are added right after the one that replaced the button, ahead of the actions and options
                insertionIndex = m_UI.IndexOfDynamicElement(addedElement) + 1;
                collectedElements?.Add(addedElement);
                if (info.FileLinkHashes != null)
                {
                    foreach (var link in info.FileLinkHashes)
                        m_UI.AddLinkHashToLinkText(link.Key, link.Value);
                }
            }
            return callstackCountToDisplay;
        }

        void BuildCallStackInfo(out List<CallStackDisplayInfo> callStackTexts, ref long allocationCount,
            CancellationToken token, ref long callstackCount,
            ref SiteIdToCallstackIndex callStacks, SourceIndex sourceIndex,
            CallStackTextOptions textOptions, long startIndex = 0)
        {
            var rootId = sourceIndex.Id switch
            {
                SourceIndex.SourceId.NativeObject => m_CachedSnapshot.NativeObjects.RootReferenceId[sourceIndex.Index],
                SourceIndex.SourceId.NativeAllocation => m_CachedSnapshot.NativeAllocations.RootReferenceId[sourceIndex.Index],
                SourceIndex.SourceId.GfxResource => m_CachedSnapshot.NativeGfxResourceReferences.RootId[sourceIndex.Index],
                SourceIndex.SourceId.NativeRootReference => sourceIndex.Index,
                _ => throw new NotImplementedException()
            };

            if (sourceIndex.Id == SourceIndex.SourceId.NativeAllocation)
            {
                callStackTexts = new List<CallStackDisplayInfo>(1);
                BuildCallStackInfo(ref callStackTexts, ref allocationCount, ref callstackCount,
                    ref callStacks, sourceIndex.Index, textOptions);
                return;
            }

            callStackTexts = new List<CallStackDisplayInfo>(k_AssumedDefaultCallstackCount);
            for (long i = startIndex; i < m_CachedSnapshot.NativeAllocations.RootReferenceId.Count; i++)
            {
                // don't throw so the calling method can still clean up native collections, but stop processing to avoid doing unnecessary work.
                if (token.IsCancellationRequested)
                    return;
                if (m_CachedSnapshot.NativeAllocations.RootReferenceId[i] == rootId)
                    BuildCallStackInfo(ref callStackTexts, ref allocationCount, ref callstackCount,
                        ref callStacks, i, textOptions);
            }
        }

        static RegionAllocationInfo CreateRegionInfo(string regionName, ulong address, ulong size, bool showAddresses) => new RegionAllocationInfo
        {
            RegionName = regionName,
            FirstAddress = address,
            AccumulatedSize = size,
            AllocationCount = 1,
            AdditionalAddresses = showAddresses ? new List<ulong>() : null,
        };

        internal static void AccumulateAllocation(ref CallStackDisplayInfo info, int regionIndex, string regionName, ulong address, ulong size, bool showAddresses)
        {
            info.TotalAllocationCount++;
            info.TotalAccumulatedSize += size;
            if (info.RegionAllocations.TryGetValue(regionIndex, out var regionInfo))
            {
                regionInfo.AllocationCount++;
                regionInfo.AccumulatedSize += size;
                regionInfo.AdditionalAddresses?.Add(address);
            }
            else
                info.RegionAllocations[regionIndex] = CreateRegionInfo(regionName, address, size, showAddresses);
        }

        /// <summary>
        /// Processes a single native allocation and either merges it into an existing
        /// <see cref="CallStackDisplayInfo"/> entry (same allocation site) or creates a new one.
        /// The readable call stack text itself is built lazily by <see cref="EnsureCallStackText"/> using <paramref name="textOptions"/>.
        /// </summary>
        /// <param name="textOptions">Read <see cref="EditorGUIUtility.isProSkin"/> and the settings on the main thread before starting any background processing.</param>
        void BuildCallStackInfo(ref List<CallStackDisplayInfo> callStackTexts, ref long allocationCount,
            ref long callstackCount,
            ref SiteIdToCallstackIndex callStacks, long nativeAllocationIndex,
            CallStackTextOptions textOptions)
        {
            var showAddresses = textOptions.ShowAddresses;
            ++allocationCount;
            var siteId = m_CachedSnapshot.NativeAllocations.AllocationSiteId[nativeAllocationIndex];
            if (siteId == CachedSnapshot.NativeAllocationSiteEntriesCache.SiteIdNullPointer)
                return;
            var address = m_CachedSnapshot.NativeAllocations.Address[nativeAllocationIndex];
            var size = m_CachedSnapshot.NativeAllocations.Size[nativeAllocationIndex];
            var regionIndex = (int)m_CachedSnapshot.NativeAllocations.MemoryRegionIndex[nativeAllocationIndex];

            if (callStacks.TryGetValue(siteId, out var indexInCallstackTexts))
            {
                var info = callStackTexts[(int)indexInCallstackTexts];
                AccumulateAllocation(ref info, regionIndex, m_CachedSnapshot.NativeMemoryRegions.MemoryRegionName[regionIndex], address, size, showAddresses);
                callStackTexts[(int)indexInCallstackTexts] = info;
                return;
            }

            var callstackInfo = m_CachedSnapshot.NativeAllocationSites.GetCallStackInfo(siteId);
            if (!callstackInfo.Valid || callstackInfo.CallstackSymbols.Count == 0)
                return;

            var regionAllocations = new Dictionary<int, RegionAllocationInfo>
            {
                [regionIndex] = CreateRegionInfo(m_CachedSnapshot.NativeMemoryRegions.MemoryRegionName[regionIndex], address, size, showAddresses)
            };
            ++callstackCount;
            callStacks.Add(siteId, callStackTexts.Count);
            callStackTexts.Add(new CallStackDisplayInfo
            {
                MemLabel = CachedSnapshot.NativeAllocationSiteEntriesCache.GetMemLabelName(m_CachedSnapshot.NativeMemoryLabels, callstackInfo.MemoryLabelIndex),
                TotalAccumulatedSize = size,
                TotalAllocationCount = 1,
                FirstRegionIndex = regionIndex,
                SiteIndex = callstackInfo.Index,
                TextOptions = textOptions,
                RegionAllocations = regionAllocations,
            });
        }


        internal void HandleGroupDetails(string title, string description)
        {
            m_UI.SetItemName(title);
            m_UI.SetDescription(description);
        }

        /// <summary>
        /// Which Selection Details handler renders a selected Unity object with a given <see cref="ObjectStatus"/>.
        /// <see cref="None"/> means that status carries no per-object details in this panel (structural/region/
        /// pure-managed statuses a selected Unity object never reaches here).
        /// </summary>
        internal enum DetailHandlerKind
        {
            None,
            DelayedDeletionQueue,
            LeakedShell,
            LeakedShellHeldByGCHandle,
            BrokenScriptReference,
            Manager,
            DynamicAsset,
            PersistentAsset,
            SceneObject,
        }

        /// <summary>
        /// Maps an <see cref="ObjectStatus"/> to the Selection Details handler for it. Written as a switch
        /// expression with NO discard arm on purpose: adding a new <see cref="ObjectStatus"/> without classifying
        /// it here raises CS8509, which is a build error under TestProject's <c>-warnaserror+</c>. That makes the
        /// "new status silently shows no details" gap a compile-time failure rather than a UI regression. Pure and
        /// side-effect free so <c>SelectedItemDetailsStatusDispatchTests</c> can verify the mapping without UI.
        /// </summary>
        // CS8524 (the *unnamed* enum value isn't covered) is suppressed: every NAMED status is handled below, and
        // a runtime value is always a defined enum member. We deliberately keep no discard arm so that adding a new
        // named status still trips CS8509 (a -warnaserror+ build error) — suppressing CS8524 keeps that gate while
        // not forcing a catch-all that would defeat it.
#pragma warning disable CS8524
        internal static DetailHandlerKind ResolveDetailHandler(ObjectStatus precomputedStatus) => precomputedStatus switch
        {
            ObjectStatus.InDelayedDeletionQueue => DetailHandlerKind.DelayedDeletionQueue,
            ObjectStatus.LeakedShell => DetailHandlerKind.LeakedShell,
            ObjectStatus.LeakedShellHeldByGCHandle => DetailHandlerKind.LeakedShellHeldByGCHandle,
            ObjectStatus.BrokenScriptReference => DetailHandlerKind.BrokenScriptReference,
            ObjectStatus.Manager => DetailHandlerKind.Manager,
            ObjectStatus.DynamicAssetLeaked or ObjectStatus.DynamicAssetReferenced or ObjectStatus.DynamicAssetDontUnload => DetailHandlerKind.DynamicAsset,
            ObjectStatus.UsedAsset or ObjectStatus.UnusedAsset or ObjectStatus.UnusedAssetDontUnload
                or ObjectStatus.UnusedAssetInAssetBundle or ObjectStatus.LeakedAssetBundle
                or ObjectStatus.UsedAssetBundle or ObjectStatus.UnusedAssetBundle => DetailHandlerKind.PersistentAsset,
            ObjectStatus.SceneObject or ObjectStatus.SceneObjectDontUnload => DetailHandlerKind.SceneObject,
            // Statuses a selected Unity object never carries into this panel (structural roots, memory regions,
            // pure-managed-object statuses). They intentionally render no per-object status/hint.
            ObjectStatus.None
                or ObjectStatus.UsedByNativeCode or ObjectStatus.GCHandleHeld or ObjectStatus.ManagedObjectReferenced
                or ObjectStatus.UnknownLiveness or ObjectStatus.ManagedTypeRoot or ObjectStatus.NativeRootAllocation
                or ObjectStatus.GCHandleEntry or ObjectStatus.PrefabRoot or ObjectStatus.SceneRoot
                or ObjectStatus.GraphicsBuffers or ObjectStatus.Untracked or ObjectStatus.Reserved
                or ObjectStatus.ExecutablesAndMapped or ObjectStatus.VirtualMachine or ObjectStatus.Unrooted
                or ObjectStatus.ReferencedUnrooted or ObjectStatus.BucketGroup
                or ObjectStatus.FrozenHeapEntry
                or ObjectStatus.StackHeld or ObjectStatus.FinalizerHeld or ObjectStatus.OtherHeld => DetailHandlerKind.None,
        };
#pragma warning restore CS8524

        void UpdateStatusAndHint(UnifiedUnityObjectInfo selectedUnityObject, ObjectStatus precomputedStatus)
        {
            switch (ResolveDetailHandler(precomputedStatus))
            {
                case DetailHandlerKind.DelayedDeletionQueue:
                    UpdateStatusAndHintForObjectsInDelayedDeletionQueue(selectedUnityObject);
                    break;
                case DetailHandlerKind.LeakedShell:
                    UpdateStatusAndHintForLeakedShellObject(selectedUnityObject);
                    break;
                case DetailHandlerKind.LeakedShellHeldByGCHandle:
                    UpdateStatusForGCHandleHeldObjectWithoutNativeObject(selectedUnityObject.ManagedObjectIndex, true);
                    break;
                case DetailHandlerKind.BrokenScriptReference:
                    UpdateStatusAndHintForBrokenScriptReference(selectedUnityObject);
                    break;
                case DetailHandlerKind.Manager:
                    UpdateStatusAndHintForManagers(selectedUnityObject);
                    break;
                case DetailHandlerKind.DynamicAsset:
                    UpdateStatusAndHintForDynamicAssets(selectedUnityObject);
                    break;
                case DetailHandlerKind.PersistentAsset:
                    UpdateStatusAndHintForPersistentAssets(selectedUnityObject, precomputedStatus);
                    break;
                case DetailHandlerKind.SceneObject:
                    UpdateStatusAndHintForSceneObjects(selectedUnityObject);
                    break;
                case DetailHandlerKind.None:
                    break;
            }
        }

        void UpdateStatusForGCHandleHeldObjectWithoutNativeObject(long managedObjectIndex, bool isUnityObjectType)
        {
            if (m_CachedSnapshot.CrawledData.IndicesOfManagedObjectsHeldByRequiredByNativeCodeAttribute.Contains(managedObjectIndex))
            {
                m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, k_StatusLabelText, TextContent.UsedByNativeCodeStatus, TextContent.UsedByNativeCodeHint);
                m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameHelp, k_HintLabelText, TextContent.UsedByNativeCodeHint, options: SelectedItemDynamicElementOptions.PlaceFirstInGroup | SelectedItemDynamicElementOptions.SelectableLabel);
            }
            else if (!isUnityObjectType && m_CachedSnapshot.CrawledData.IndicesOfPureManagedObjectsHeldByNonNativeObjectRelatedGCHandle.Contains(managedObjectIndex))
            {
                m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, k_StatusLabelText, TextContent.GCHandleHeldManagedObjectStatus, TextContent.GCHandleHeldManagedObjectHint);
                m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameHelp, k_HintLabelText, TextContent.GCHandleHeldManagedObjectHint, options: SelectedItemDynamicElementOptions.PlaceFirstInGroup | SelectedItemDynamicElementOptions.SelectableLabel);
            }
            else if (isUnityObjectType || m_CachedSnapshot.CrawledData.IndicesOfManagedPotentialUnityObjectsHeldByNonNativeObjectRelatedGCHandle.Contains(managedObjectIndex))
            {
                // There may be some types that do not get properly found to be Unity Object types but which have objects with the UnityEngine.Object native link field (m_EntityId)
                m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, k_StatusLabelText, TextContent.LeakedShellHeldByGCHandleStatus, TextContent.LeakedShellHeldByGCHandleHint);
                m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameHelp, k_HintLabelText, TextContent.LeakedShellHeldByGCHandleHint, options: SelectedItemDynamicElementOptions.PlaceFirstInGroup | SelectedItemDynamicElementOptions.SelectableLabel);
            }
            else
            {
                // this case should normally be captured via IndicesOfPureManagedObjectsHeldByNonNativeObjectRelatedGCHandle
                m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, k_StatusLabelText, TextContent.HeldByGCHandleStatus, TextContent.HeldByGCHandleHint);
                m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameHelp, k_HintLabelText, TextContent.HeldByGCHandleHint, options: SelectedItemDynamicElementOptions.PlaceFirstInGroup | SelectedItemDynamicElementOptions.SelectableLabel);
            }
        }

        void UpdateStatusAndHintForObjectsInDelayedDeletionQueue(UnifiedUnityObjectInfo selectedUnityObject)
        {
            m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, k_StatusLabelText, TextContent.InDelayedDeletionQueueStatus, TextContent.InDelayedDeletionQueueHint);
            m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameHelp, k_HintLabelText, TextContent.InDelayedDeletionQueueHint, options: SelectedItemDynamicElementOptions.PlaceFirstInGroup | SelectedItemDynamicElementOptions.SelectableLabel);
        }

        void UpdateStatusAndHintForLeakedShellObject(UnifiedUnityObjectInfo selectedUnityObject)
        {
            var statusSummary = string.Format(TextContent.LeakedShellStatusFormat,
                selectedUnityObject.ManagedRefCount > 0 ? TextContent.LeakedShellStatusReferenced : TextContent.LeakedShellStatusCollectable,
                selectedUnityObject.IsSceneObject ? TextContent.LeakedShellOfSceneObject : TextContent.LeakedShellOfAsset);

            var hint = string.Format(TextContent.LeakedShellHintFormat,
                selectedUnityObject.IsSceneObject ? TextContent.LeakedShellHintSceneLabel : TextContent.LeakedShellHintAssetBundleLabel,
                selectedUnityObject.ManagedRefCount > 0 ? TextContent.LeakedShellHintReferencedEnding : TextContent.LeakedShellHintUnreferencedEnding);

            m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, k_StatusLabelText, statusSummary, hint);
            m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameHelp, k_HintLabelText, hint, options: SelectedItemDynamicElementOptions.PlaceFirstInGroup | SelectedItemDynamicElementOptions.SelectableLabel);
        }

        void UpdateStatusAndHintForDynamicAssets(UnifiedUnityObjectInfo selectedUnityObject)
        {
            var referenced = selectedUnityObject.TotalRefCount > 0 ? TextContent.DynamicAssetStatusReferenced : string.Empty;
            var state = selectedUnityObject.IsDontUnload ? TextContent.DynamicAssetStatusDontDestroyOnLoad
                : selectedUnityObject.TotalRefCount == 0 ? TextContent.DynamicAssetStatusLeaked
                : string.Empty;
            var needsUpperCase = string.IsNullOrEmpty(referenced) && string.IsNullOrEmpty(state);
            var dynamically = needsUpperCase ? TextContent.DynamicAssetStatusDynamically : TextContent.DynamicAssetStatusDynamicallyLower;
            var creationSuffix = m_CachedSnapshot.HasEntityIDAs8ByteStructs ? TextContent.DynamicAssetStatusCreatedSuffix : selectedUnityObject.IsRuntimeCreated ? TextContent.DynamicAssetStatusRuntimeCreatedSuffix : TextContent.DynamicAssetStatusBuildTimeCreatedSuffix;

            var statusSummary = string.Format(TextContent.DynamicAssetStatusFormat,
                referenced, state, dynamically, creationSuffix, TextContent.DynamicAssetStatusAsset);

            var newObjectTypeConstruction = "'new " + (selectedUnityObject.Type.HasManagedType ? selectedUnityObject.ManagedTypeName : selectedUnityObject.NativeTypeName) + "()'. ";

            string hintEnding;
            if (selectedUnityObject.IsDontUnload)
                hintEnding = TextContent.DynamicAssetHintDontDestroyOnLoad;
            else if (selectedUnityObject.TotalRefCount > 0)
                hintEnding = TextContent.DynamicAssetHintReferenced;
            else
                hintEnding = TextContent.DynamicAssetHintLeakedFormat;

            var hint = string.Format(TextContent.DynamicAssetHintFormat, newObjectTypeConstruction, hintEnding);

            m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, k_StatusLabelText, statusSummary, hint);
            m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameHelp, k_HintLabelText, hint, options: SelectedItemDynamicElementOptions.PlaceFirstInGroup | SelectedItemDynamicElementOptions.SelectableLabel);

            if ((m_CachedSnapshot.HasEntityIDAs8ByteStructs || selectedUnityObject.IsRuntimeCreated) && string.IsNullOrEmpty(selectedUnityObject.NativeObjectName))
            {
                m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameHelp, TextContent.TipRowLabel, string.Format(TextContent.TipUnnamedDynamicAssetFormat, newObjectTypeConstruction));
            }
        }

        void UpdateStatusAndHintForBrokenScriptReference(UnifiedUnityObjectInfo selectedUnityObject)
        {
            m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, k_StatusLabelText, TextContent.ObjectStatusBrokenScriptReference, TextContent.PersistentAssetHintBrokenScript);
            m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameHelp, k_HintLabelText, TextContent.PersistentAssetHintBrokenScript, options: SelectedItemDynamicElementOptions.PlaceFirstInGroup | SelectedItemDynamicElementOptions.SelectableLabel);
        }

        void UpdateStatusAndHintForPersistentAssets(UnifiedUnityObjectInfo selectedUnityObject, ObjectStatus precomputedStatus)
        {
            // AssetBundle-specific statuses get their dedicated label + hint. This must include
            // UnusedAssetInAssetBundle: such an asset has TotalRefCount > 0 (the bundle references it),
            // so the generic path below would misreport it as a used asset.
            if (precomputedStatus is ObjectStatus.UsedAssetBundle or ObjectStatus.UnusedAssetBundle
                or ObjectStatus.LeakedAssetBundle or ObjectStatus.UnusedAssetInAssetBundle)
            {
                var (bundleStatus, bundleHint) = precomputedStatus switch
                {
                    ObjectStatus.UsedAssetBundle => (TextContent.ObjectStatusUsedAssetBundle, TextContent.ObjectStatusUsedAssetBundleTooltip),
                    ObjectStatus.UnusedAssetBundle => (TextContent.ObjectStatusUnusedAssetBundle, TextContent.ObjectStatusUnusedAssetBundleTooltip),
                    ObjectStatus.UnusedAssetInAssetBundle => (TextContent.ObjectStatusUnusedAssetInAssetBundle, TextContent.ObjectStatusUnusedAssetInAssetBundleTooltip),
                    _ => (TextContent.ObjectStatusLeakedAssetBundle, TextContent.ObjectStatusLeakedAssetBundleTooltip),
                };
                m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, k_StatusLabelText, bundleStatus, bundleHint);
                m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameHelp, k_HintLabelText, bundleHint, options: SelectedItemDynamicElementOptions.PlaceFirstInGroup | SelectedItemDynamicElementOptions.SelectableLabel);
                return;
            }

            var statusSummary = string.Format(TextContent.PersistentAssetStatusFormat,
                selectedUnityObject.TotalRefCount > 0 ? TextContent.PersistentAssetStatusUsed : TextContent.PersistentAssetStatusUnused,
                selectedUnityObject.IsDontUnload ? TextContent.PersistentAssetStatusDontDestroyOnLoad : string.Empty,
                m_CachedSnapshot.HasEntityIDAs8ByteStructs ? "" : (selectedUnityObject.IsRuntimeCreated ? TextContent.PersistentAssetStatusRuntimeCreated : TextContent.PersistentAssetStatusLoaded));

            string hint;
            if (!m_CachedSnapshot.HasEntityIDAs8ByteStructs && selectedUnityObject.IsRuntimeCreated)
                hint = TextContent.PersistentAssetHintRuntimeCreated;
            else if (selectedUnityObject.TotalRefCount > 0)
                hint = TextContent.PersistentAssetHintUsed;
            else if (selectedUnityObject.IsDontUnload)
                hint = TextContent.PersistentAssetHintDontDestroyOnLoad;
            // Fallback for snapshots without RootAndImpactInfo: there is no precomputed BrokenScriptReference
            // status to route these to UpdateStatusAndHintForBrokenScriptReference, so detect them here.
            else if (RootAndImpactInfo.UnreferencedNativeObjectIsBrokenScriptingTypeObject(m_CachedSnapshot, selectedUnityObject.NativeObjectIndex))
                hint = TextContent.PersistentAssetHintBrokenScript;
            else
                hint = TextContent.PersistentAssetHintUnused;

            m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, k_StatusLabelText, statusSummary, hint);
            m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameHelp, k_HintLabelText, hint, options: SelectedItemDynamicElementOptions.PlaceFirstInGroup | SelectedItemDynamicElementOptions.SelectableLabel);
        }

        void UpdateStatusAndHintForSceneObjects(UnifiedUnityObjectInfo selectedUnityObject)
        {
            var statusSummary = string.Format(TextContent.SceneObjectStatusFormat,
                m_CachedSnapshot.HasEntityIDAs8ByteStructs ? "" : (selectedUnityObject.IsRuntimeCreated ? TextContent.SceneObjectStatusRuntimeCreated : TextContent.SceneObjectStatusLoaded),
                selectedUnityObject.IsDontUnload ? TextContent.SceneObjectStatusDontDestroyOnLoad : string.Empty);

            var hint = TextContent.SceneObjectHintIntro +
                (m_CachedSnapshot.HasEntityIDAs8ByteStructs ? "" : (selectedUnityObject.IsRuntimeCreated ? TextContent.SceneObjectHintInstantiated : TextContent.SceneObjectHintLoaded)) +
                (selectedUnityObject.IsDontUnload ? TextContent.SceneObjectHintDontDestroyOnLoad :
                    (selectedUnityObject.IsGameObject ? TextContent.SceneObjectHintUnloadGameObject : TextContent.SceneObjectHintUnloadComponent) +
                    (selectedUnityObject.HasManagedSide ? TextContent.SceneObjectHintManagedShellWarning : ""));

            m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, k_StatusLabelText, statusSummary, hint);
            m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameHelp, k_HintLabelText, hint, options: SelectedItemDynamicElementOptions.PlaceFirstInGroup | SelectedItemDynamicElementOptions.SelectableLabel);

            if (NativeObjectEntriesCache.IsInvalidHideFlagUsageForNonPersistentSceneObjects(selectedUnityObject.HideFlags))
            {
                var typeName = selectedUnityObject.ManagedTypeIndex >= 0 ? selectedUnityObject.ManagedTypeName : selectedUnityObject.NativeTypeName;
                m_UI.AddInfoBox(SelectedItemDetailsPanel.GroupNameBasic, new InfoBox()
                {
                    IssueLevel = (InfoBox.IssueType)SnapshotIssuesModel.IssueLevel.Warning,
                    Message = string.Format(TextContent.NonpersistentSceneObjectWithInvalidDontDestroyOnLoadHideFlagWarningFormatString, typeName, selectedUnityObject.NativeObjectName),
                });
            }
        }

        void UpdateStatusAndHintForManagers(UnifiedUnityObjectInfo selectedUnityObject)
        {
            var statusSummary = TextContent.NativeManagerStatus;
            var hint = TextContent.NativeManagerHint;

            m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameBasic, k_StatusLabelText, statusSummary, hint);
            m_UI.AddDynamicElement(SelectedItemDetailsPanel.GroupNameHelp, k_HintLabelText, hint, options: SelectedItemDynamicElementOptions.PlaceFirstInGroup | SelectedItemDynamicElementOptions.SelectableLabel);
        }

        void CancelCallStackBuildIfRunning()
        {
            if (m_CallStackBuildCancellation != null && !m_CallStackBuildCancellation.IsCancellationRequested)
            {
                m_CallStackBuildCancellation.Cancel();
                m_CallStackBuildCancellation.Dispose();
                m_CallStackBuildCancellation = null;
                AsyncTaskHelper.DisposeTaskAsync(m_CallstackWorkerTask).Wait();
                m_CallstackWorkerTask = null;
            }
        }

        public void Dispose()
        {
            CancelCallStackBuildIfRunning();
        }

        /***
         * Current List of Statuses:
         * - "Native Manager"
         * - "Referenced Leaked Managed Shell of a Scene Object"
         * - "Referenced Leaked Managed Shell of an Asset"
         *
         * - "Dynamically & runtime created Asset"
         * - "Dynamically & build-time created Asset"
         * - "Referenced dynamically & runtime created Asset"
         * - "Referenced dynamically & build-time created Asset "
         * - "Referenced DontDestroyOnLoad dynamically & runtime created Asset"
         * - "Referenced DontDestroyOnLoad dynamically & build-time created Asset"
         * - "Referenced Leaked dynamically & runtime created Asset"
         * - "Referenced Leaked dynamically & build-time created Asset"
         *
         * - "Used Runtime Created Asset"
         * - "Used Loaded Asset"
         * - "Used DontDestroyOnLoad Runtime Created Asset"
         * - "Used DontDestroyOnLoad Loaded Asset"
         * - "Unused Runtime Created Loaded Asset"
         * - "Unused Loaded Asset"
         * - "Unused DontDestroyOnLoad Runtime Created Loaded Asset"
         * - "Unused DontDestroyOnLoad Loaded Asset"
         *
         * - "Runtime Created Scene Object"
         * - "Runtime Created DontDestroyOnLoad Scene Object"
         * - "Loaded Scene Object"
         * - "Loaded DontDestroyOnLoad Scene Object"
         *
         * - "Empty Array Required by Unity's subsystems"
         *   - "This array's Type is marked with a [UsedByNativeCode] or [RequiredByNativeCode] Attribute in the Unity code-base and the array exists so that the Type is not compiled out on build. It is held in memory via a GCHandle. You can search the public C# reference repository for those attributes https://github.com/Unity-Technologies/UnityCsReference/."
         * - "Held Alive By GCHandle"
         *   - "This Object is pinned or otherwise held in memory because a GCHandle was allocated for it."
         * - "Bug: Liveness Reason Unknown"
         *   - "There is no reference pointing to this object and no GCHandle reported for it. This is a Bug, please report it using 'Help > Report a Bug' and attach the snapshot to the report."
         *
         *
         * Theoretically possible in the future but not yet found by the memory profiler:
         * - "GC.Collect()-able Leaked Managed Shell of a Scene Object"
         * - "GC.Collect()-able Leaked Managed Shell of an Asset"
         *
         */
    }
}
