using System;
using System.Collections.Generic;
using System.Linq;
using Unity.MemoryProfiler.Editor.UI;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;
using TreeView = UnityEngine.UIElements.TreeView;

namespace Unity.MemoryProfiler.Editor
{
    internal class SnapshotFilesListViewController : ViewController
    {
        const string k_UxmlAssetGuid = "87018144588dc0643b5a69ad32eb2571";
        const string k_UxmlTreeItemGuid = "ff52c1ab702481a49a414c311d8c6914";
        const string k_TreePersistencyKey = "com.unity.memoryprofiler.snapshotfileslistviewcontroller.treeview";
        const string k_TreePersistencyItemIdsKey = "com.unity.memoryprofiler.snapshotfileslistviewcontroller.treeview.itemids";

        const string k_UxmlTreeView = "memory-profiler-snapshots__tree-view";
        const string k_UxmlNoSnapshotsHint = "memory-profiler-snapshots__no-snapshots-message";
        const string k_UxmlTreeViewItemSession = "memory-profiler-snapshots__card__session-label";
        const string k_UxmlTreeViewItemSnapshot = "memory-profiler-snapshots__card__snapshots-container";

        readonly struct SnapshotItemData
        {
            public SnapshotItemData(string name, bool sessionGroup, SnapshotFileModel fileData)
            {
                Name = name;
                SessionGroup = sessionGroup;
                FileData = fileData;
            }

            public string Name { get; }
            public bool SessionGroup { get; }
            public SnapshotFileModel FileData { get; }
        }

        // Model
        SnapshotDataService m_SnapshotDataService;
        ScreenshotsManager m_ScreenshotsManager;

        // View
        TreeView m_SnapshotsCollection;
        VisualElement m_NoSnapshotsMessage;
        Dictionary<int, SnapshotFileItemViewController> m_TreeViewControllers;

        internal TreeView SnapshotsCollectionForTesting => m_SnapshotsCollection;
        internal bool HasPendingTreeRefreshForTesting => m_PendingTreeRefreshes > 0;
        int m_PendingTreeRefreshes;

        public SnapshotFilesListViewController(SnapshotDataService snapshotDataService, ScreenshotsManager screenshotsManager)
        {
            m_SnapshotDataService = snapshotDataService;
            m_ScreenshotsManager = screenshotsManager;

            m_TreeViewControllers = new Dictionary<int, SnapshotFileItemViewController>();

            m_SnapshotDataService.LoadedSnapshotsChanged += RefreshView;
            m_SnapshotDataService.CompareModeChanged += RefreshView;
            m_SnapshotDataService.AllSnapshotsChanged += RefreshView;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                m_SnapshotDataService.LoadedSnapshotsChanged -= RefreshView;
                m_SnapshotDataService.CompareModeChanged -= RefreshView;
                m_SnapshotDataService.AllSnapshotsChanged -= RefreshView;
                foreach (var snapshotItemData in m_TreeViewControllers)
                    snapshotItemData.Value.Dispose();
            }

            base.Dispose(disposing);
        }

        protected override VisualElement LoadView()
        {
            var view = ViewControllerUtility.LoadVisualTreeFromUxml(k_UxmlAssetGuid);
            if (view == null)
                throw new InvalidOperationException("Unable to create view from Uxml. Uxml must contain at least one child element.");

            GatherReferencesInView(view);

            return view;
        }

        protected override void ViewLoaded()
        {
            base.ViewLoaded();
            RefreshView();
        }

        void GatherReferencesInView(VisualElement view)
        {
            m_SnapshotsCollection = view.Q<TreeView>(k_UxmlTreeView);
            // Selection is not handled via the Tree View.
            // If a selection was made via the Tree View controls, e.g. by starting a click on a snapshot and ending it outside of it, clear it.
            // Without this, users could end up with a blue selection highlight on a snapshot that wasn't opened.
            m_SnapshotsCollection.selectedIndicesChanged += OnSelectedIndicesChanged;
            m_SnapshotsCollection.viewDataKey = k_TreePersistencyKey;
            m_NoSnapshotsMessage = view.Q(k_UxmlNoSnapshotsHint);
        }

        void RefreshView()
        {
            bool hasSnapshots = m_SnapshotDataService.AllSnapshots.Count > 0;
            UIElementsHelper.SetVisibility(m_SnapshotsCollection, hasSnapshots);
            UIElementsHelper.SetVisibility(m_NoSnapshotsMessage, !hasSnapshots);

            RefreshTreeView();
        }

        void RefreshTreeView()
        {
            m_SnapshotsCollection.virtualizationMethod = CollectionVirtualizationMethod.DynamicHeight;
            m_SnapshotsCollection.makeItem = MakeTreeItem;
            m_SnapshotsCollection.bindItem = BindTreeItem;
            m_SnapshotsCollection.unbindItem = UnbindTreeItem;

            var fullSnapshotList = m_SnapshotDataService.FullSnapshotList;
            if (fullSnapshotList.AllSnapshots.Count == 0)
            {
                m_SnapshotsCollection.SetRootItems(new List<TreeViewItemData<SnapshotItemData>>());
                return;
            }

            // Build tree
            var tree = new List<TreeViewItemData<SnapshotItemData>>();
            var usedIds = new HashSet<int>();
            foreach (var sessionId in fullSnapshotList.SortedSessionIds)
            {
                // add all session ids to usedIds so we can avoid duplicates in their children
                var sessionTreeItemId = (int)sessionId;
                usedIds.Add(sessionTreeItemId);
            }

            var oldItemEntries = new HashSet<int>(SessionState.GetIntArray(k_TreePersistencyItemIdsKey, Array.Empty<int>()));
            var sessionsToExpand = new HashSet<int>();
            foreach (var sessionId in fullSnapshotList.SortedSessionIds)
            {
                // Add all snapshots with the same session id
                var children = fullSnapshotList.SessionsMap[sessionId];
                var sessionTreeItemId = (int)sessionId;
                var childrenItems = new List<TreeViewItemData<SnapshotItemData>>();
                foreach (var child in children)
                {
                    // generate a persistent tree item id based on the session ID and the snapshot file name.
                    var snapshotTreeItemId = sessionTreeItemId + child.Name.GetHashCode();

                    // in case of snapshotId clashes, increment it until it is unique
                    while (usedIds.Contains(snapshotTreeItemId))
                        snapshotTreeItemId++;

                    usedIds.Add(snapshotTreeItemId);
                    childrenItems.Add(new TreeViewItemData<SnapshotItemData>(snapshotTreeItemId, new SnapshotItemData(child.Name, false, child)));

                    if (!oldItemEntries.Contains(snapshotTreeItemId))
                        // There's been an addition/name change in the snapshots of this session, so we need to expand it to show that change
                        // There is a minor chance of false positives here when we have to increment the id more often than before due to clashes,
                        // but it's not a likely scenario, nor a big deal
                        sessionsToExpand.Add(sessionTreeItemId);
                }

                // Generate session name
                var sessionName = String.Format($"{m_SnapshotDataService.SessionNames[sessionId]} - {children.First().ProductName}");
                var groupItem = new TreeViewItemData<SnapshotItemData>(sessionTreeItemId, new SnapshotItemData(sessionName, true, null), childrenItems);
                tree.Add(groupItem);
            }

            SessionState.SetIntArray(k_TreePersistencyItemIdsKey, usedIds.ToArray());

            // Clear up items that have been removed from disk.
            // Technically UnbindTreeItem should take care of these but better save than leaking memory

            var itemsToClear = new List<int>();
            foreach (var keyValuePair in m_TreeViewControllers)
            {
                var found = false;
                foreach (var snapshotFileModel in fullSnapshotList.AllSnapshots)
                {
                    if (snapshotFileModel.Equals(keyValuePair.Value.Model))
                    {
                        found = true;
                        break;
                    }
                }

                if (found)
                    continue;

                keyValuePair.Value.Dispose();
                itemsToClear.Add(keyValuePair.Key);
            }

            // Remove items from dictionary now we've finished iterating it
            foreach (var itemToClear in itemsToClear)
                m_TreeViewControllers.Remove(itemToClear);

            // Add a delayed execution here to avoid Windows scrolling to the wrong place: PROFB-333
            m_PendingTreeRefreshes++;
            m_SnapshotsCollection.schedule.Execute(() =>
            {
                m_SnapshotsCollection.SetRootItems(tree);
                m_SnapshotsCollection.RefreshItems();

                if (sessionsToExpand.Count > 0)
                {
                    // Expand everything next frame, as otherwise
                    // TreeView might expand it wrongly
                    m_SnapshotsCollection.schedule.Execute(() =>
                    {
                        foreach (var id in sessionsToExpand)
                        {
                            m_SnapshotsCollection.ExpandItem(id);
                        }
                        m_PendingTreeRefreshes--;
                    });
                }
                else
                    m_PendingTreeRefreshes--;
            });

        }

        void OnSelectedIndicesChanged(IEnumerable<int> indices)
        {
            m_SnapshotsCollection.ClearSelection();
        }

        void OnTreeItemPointerDown(PointerDownEvent evt)
        {
            if (evt.button == 0 && evt.currentTarget is VisualElement { userData: int })
                evt.StopPropagation();
        }

        void OnTreeItemClick(ClickEvent evt)
        {
            if (!(evt.currentTarget is VisualElement element) || !(element.userData is int sessionItemId))
                return;

            evt.StopPropagation();
            if (m_SnapshotsCollection.IsExpanded(sessionItemId))
                m_SnapshotsCollection.CollapseItem(sessionItemId);
            else
                m_SnapshotsCollection.ExpandItem(sessionItemId);

            RestoreRowHover(element, evt.position);
        }

        // Expanding or collapsing clears the hover state of the row under a still cursor without any pointer leave event.
        static void RestoreRowHover(VisualElement element, Vector3 pointerPosition)
        {
            var row = element;
            while (row != null && !row.ClassListContains(BaseVerticalCollectionView.itemUssClassName))
                row = row.parent;
            if (row == null)
                return;

            row.schedule.Execute(() =>
            {
                if (!row.worldBound.Contains(pointerPosition))
                    return;
                using (var enter = PointerEnterEvent.GetPooled(new Event { type = EventType.MouseMove, mousePosition = pointerPosition }))
                {
                    enter.target = row;
                    row.SendEvent(enter);
                }
            }).ExecuteLater(0);
        }

        VisualElement MakeTreeItem()
        {
            var item = ViewControllerUtility.LoadVisualTreeFromUxml(k_UxmlTreeItemGuid);
            item.RegisterCallback<PointerDownEvent>(OnTreeItemPointerDown);
            item.RegisterCallback<ClickEvent>(OnTreeItemClick);
            return item;
        }

        void BindTreeItem(VisualElement element, int index)
        {
            var itemData = m_SnapshotsCollection.GetItemDataForIndex<SnapshotItemData>(index);
            element.userData = itemData.SessionGroup ? (object)m_SnapshotsCollection.GetIdForIndex(index) : null;

            var sessionCard = element.Q<Label>(k_UxmlTreeViewItemSession);
            var fileDataCard = element.Q(k_UxmlTreeViewItemSnapshot);
            UIElementsHelper.SetVisibility(sessionCard, itemData.SessionGroup);
            UIElementsHelper.SetVisibility(fileDataCard, !itemData.SessionGroup);
            if (!itemData.SessionGroup)
            {
                var itemId = m_SnapshotsCollection.GetIdForIndex(index);

                // itemId is only unique within this tree build: it's derived from a session id plus a
                // name hash with collision resolution by iteration order, so the same id can be handed
                // to a different snapshot across rebuilds (e.g. same-basename snapshots in different
                // sessions/subdirectories). Reuse the cached controller only if it still refers to the
                // snapshot this id maps to now; otherwise dispose it and start fresh.
                if (!m_TreeViewControllers.TryGetValue(itemId, out var viewController) || !viewController.Model.Equals(itemData.FileData))
                {
                    if (viewController != null && IsChild(viewController))
                        RemoveChild(viewController);
                    viewController?.Dispose();
                    viewController = new SnapshotFileItemViewController(itemData.FileData, m_SnapshotDataService, m_ScreenshotsManager);
                }

                var loadedState = SnapshotLoadedState.None;
                if (m_SnapshotDataService.CompareMode)
                {
                    if (PathHelpers.IsSamePath(m_SnapshotDataService.Base?.FullPath, itemData.FileData.FullPath))
                        loadedState = SnapshotLoadedState.LoadedBase;
                    else if (PathHelpers.IsSamePath(m_SnapshotDataService.Compared?.FullPath, itemData.FileData.FullPath))
                        loadedState = SnapshotLoadedState.LoadedCompare;
                }
                else if (PathHelpers.IsSamePath(m_SnapshotDataService.Base?.FullPath, itemData.FileData.FullPath))
                    loadedState = SnapshotLoadedState.Loaded;
                viewController.LoadedState = loadedState;

                fileDataCard.Add(viewController.View);
                AddChild(viewController);
                m_TreeViewControllers[itemId] = viewController;
            }
            else
                sessionCard.text = itemData.Name;
        }

        void UnbindTreeItem(VisualElement element, int index)
        {
            var itemData = m_SnapshotsCollection.GetItemDataForIndex<SnapshotItemData>(index);
            if (itemData.SessionGroup)
                return;

            var fileDataCard = element.Q(k_UxmlTreeViewItemSnapshot);
            fileDataCard.Clear();

            var itemId = m_SnapshotsCollection.GetIdForIndex(index);
            if (!m_TreeViewControllers.TryGetValue(itemId, out var viewController))
                return;

            RemoveChild(viewController);
            // Cleanup happens in RefreshTreeView so that items that only get unbound due to a view refresh, are retained
            //m_TreeViewControllers[itemId].Dispose();
            //m_TreeViewControllers.Remove(itemId);
        }
    }
}
