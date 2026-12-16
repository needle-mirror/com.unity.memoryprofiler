using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Unity.MemoryProfiler.Editor.EnumerationUtilities;
using Unity.MemoryProfiler.Editor.Format.QueriedSnapshot;
using Unity.MemoryProfiler.Editor.Managed;
using Unity.MemoryProfiler.Editor.UI;
using Unity.MemoryProfiler.Editor.UIContentData;
using Unity.Profiling;
using UnityEditor;
using UnityEngine;
#if LIFECYCLE_APIS_AVAILABLE
using Unity.Scripting.LifecycleManagement;
#endif

namespace Unity.MemoryProfiler.Editor
{
    interface ISnapshotDataService
    {
        void SetSnapshotsFolderDirty();
        void UnloadAll();
        string GetSnapshotFolderPath();
        /// <summary>True while a background folder sync (triggered by Import, Delete, or directory changes) is in progress.</summary>
        bool IsSnapshotFolderSyncing { get; }
    }

    enum SnapshotLoadedState
    {
        None,
        Loaded,
        LoadedBase,
        LoadedCompare
    }

#if LIFECYCLE_APIS_AVAILABLE
    [NoAutoStaticsCleanup]
#endif
    internal class SnapshotDataService : IDisposable, ISnapshotDataService
    {
        const int k_MaxFilenameLengthBytes = 255; // Limit on Mac/Linux

        static readonly ProfilerMarker s_ProcessSnapshotMarker = new ProfilerMarker("Post Process and Crawl snapshot");

        bool m_CompareMode;
        CachedSnapshot m_BaseSnapshot;
        CachedSnapshot m_ComparedSnapshot;

        SnapshotFileListModel m_SnapshotFileListModel;
        CancellationTokenSource m_BuildAllSnapshotsCTS;
        FileSystemWatcherUnity m_SnapshotFolderWatcher;
        bool m_SnapshotFolderIsDirty;
        bool m_SnapshotFolderWasDeleted;
        [NonSerialized]
        bool m_Disposed;

        public bool IsSnapshotFolderSyncing => m_BuildAllSnapshotsCTS != null;

        public bool SnapshotListModelIsUpToDate
        {
            get
            {
                if (m_SnapshotFolderIsDirty || m_SnapshotFileListModel == null || m_SnapshotFolderWatcher == null)
                {
                    return false;
                }
                m_SnapshotFolderWatcher.Refresh();
                return m_SnapshotFileListModel.SnapshotDirectoryLastWriteTimestampUtc >= m_SnapshotFolderWatcher.Directory.LastWriteTimeUtc;
            }
        }

        public SnapshotDataService()
        {
            var allSnapshots = new List<SnapshotFileModel>();
            // Build an empty list model
            var listBuilder = new SnapshotFileListModelBuilder(allSnapshots, DateTime.MinValue);
            m_SnapshotFileListModel = listBuilder.Build();

            SetupSnapshotFolderWatcher();
            SyncSnapshotsFolder();

            EditorApplication.update -= Update;
            EditorApplication.update += Update;
            MemoryProfilerSettings.SnapshotStoragePathChanged += SetupSnapshotFolderWatcher;
        }

        void Update()
        {
            if (m_Disposed)
            {
                // Disposing might happen while the Update calls are being cycled through,
                // so the previous deregistration might not have affected the list of event subscribers currently being called yet.
                // Just for good measure, deregister again here though.
                EditorApplication.update -= Update;
                return;
            }

            if (m_SnapshotFolderWasDeleted)
            {
                // delayed folder restoring on main thread
                m_SnapshotFolderWasDeleted = false;
                SetupSnapshotFolderWatcher();
            }

            if (m_SnapshotFolderIsDirty)
            {
                SyncSnapshotsFolder();
            }
        }

        void DirectoryChanged(FileSystemWatcherUnity.State state, object exception)
        {
            switch (state)
            {
                case FileSystemWatcherUnity.State.None:
                    break;
                case FileSystemWatcherUnity.State.Changed:
                    SetSnapshotsFolderDirty();
                    break;
                case FileSystemWatcherUnity.State.DirectoryDeleted:
                    // Delay setting up a new watcher to the Update cycle so it happens on the main thread
                    // Otherwise this method (as it's called by the task worker thread) will silently fail in EditorPrefs.GetString when fetching the directory to recreate
                    m_SnapshotFolderWasDeleted = true;

                    break;
                case FileSystemWatcherUnity.State.Exception:
                    Debug.LogException(exception as Exception);
                    SetupSnapshotFolderWatcher();
                    break;
                default:
                    break;
            }
        }

        void SetupSnapshotFolderWatcher()
        {
            var path = GetOrCreateSnapshotFolderPath();

            m_SnapshotFolderWatcher?.Dispose();
            m_SnapshotFolderWatcher = null;
            // A missing non-default folder is retried on the next sync, after the user had a chance to create it.
            if (!Directory.Exists(path))
                return;
            m_SnapshotFolderWatcher = new FileSystemWatcherUnity(path);
            m_SnapshotFolderWatcher.Changed += DirectoryChanged;

            // Always assume the directory is dirty after setup
            m_SnapshotFolderIsDirty = true;
        }

        public bool CompareMode
        {
            get { return m_CompareMode; }
            set
            {
                if (m_CompareMode == value)
                    return;

                m_CompareMode = value;
                CompareModeChanged?.Invoke();
            }
        }

        public CachedSnapshot Base => m_BaseSnapshot;
        public CachedSnapshot Compared => m_ComparedSnapshot;
        public IReadOnlyList<SnapshotFileModel> AllSnapshots => m_SnapshotFileListModel.AllSnapshots;
        public IReadOnlyDictionary<uint, string> SessionNames => m_SnapshotFileListModel.SessionNames;
        public SnapshotFileListModel FullSnapshotList => m_SnapshotFileListModel;

        public event Action CompareModeChanged;
        public event Action AboutToUnloadSnapshot;
        public event Action LoadedSnapshotsChanged;
        public event Action AllSnapshotsChanged;

        public CachedSnapshot LoadWithoutLoadingToUI(string filePath, bool crawlEvenIfNotYetOpened = true)
        {
            if (IsOpen(filePath))
            {
                if (Base.FullPath == filePath)
                    return Base;
                else if (Compared.FullPath == filePath)
                    return Compared;
#if ENABLE_MEMORY_PROFILER_DEBUG
                else
                    throw new NotImplementedException("LoadWithoutLoadingToUI was not implemented for a UI with more than two open snapshots.");
#endif
            }

            var reader = new FileReader();
            ReadError err = reader.Open(filePath);
            if (err != ReadError.Success)
            {
                // Close and dispose the reader
                reader.Close();
                throw new IOException($"Failed to open the file at {filePath}. Read Error {err}.");
            }
            return LoadSnapshot(reader, crawlEvenIfNotYetOpened);
        }

        public void Load(string filePath)
        {
            if (IsOpen(filePath))
                return;

            var reader = new FileReader();
            ReadError err = reader.Open(filePath);
            if (err != ReadError.Success)
            {
                // Close and dispose the reader
                reader.Close();
                return;
            }

            try
            {
                if (m_CompareMode)
                {
                    if (m_BaseSnapshot != null)
                    {
                        UnloadSnapshot(ref m_ComparedSnapshot);
                        m_ComparedSnapshot = LoadSnapshot(reader);
                    }
                    else
                        m_BaseSnapshot = LoadSnapshot(reader);
                }
                else if (m_ComparedSnapshot != null)
                {
                    // When looking at a single snapshot with another snapshot still open, but loading a new one,
                    // unload the compared one first (order of unloading/ maintaining the assumption that if
                    // any snapshots are loaded, it is the base one and only *maybe* the compared one).
                    UnloadSnapshot(ref m_ComparedSnapshot);
                    m_ComparedSnapshot = LoadSnapshot(reader);
                    // Then swap to the newly loaded one
                    Swap();
                }
                else
                {
                    UnloadSnapshot(ref m_BaseSnapshot);
                    m_BaseSnapshot = LoadSnapshot(reader);
                }
            }
            catch
            {
                // don't throw the exception explicitly but do a generic rethrow in order to not stomp the callstack
                throw;
            }
            finally
            {
                // Don't let an exception prevent the UI from getting update,
                // otherwise the UI gets into a limbo state where a snapshot is unloaded but still there in UI.
                LoadedSnapshotsChanged?.Invoke();
            }
        }

        public void Unload(string filePath)
        {
            if (PathHelpers.IsSamePath(m_BaseSnapshot?.FullPath, filePath))
            {
                // Swap snapshots to make compared snapshot as base
                (m_BaseSnapshot, m_ComparedSnapshot) = (m_ComparedSnapshot, m_BaseSnapshot);
                UnloadSnapshot(ref m_ComparedSnapshot);
            }
            else if (PathHelpers.IsSamePath(m_ComparedSnapshot?.FullPath, filePath))
                UnloadSnapshot(ref m_ComparedSnapshot);
            else
                Debug.LogError("Trying to unload file which isn't loaded: " + filePath);

            LoadedSnapshotsChanged?.Invoke();
        }

        public void UnloadAll()
        {
            if ((m_BaseSnapshot == null) && (m_ComparedSnapshot == null))
                return;

            // always unload Compared first as some code only checks if there are any snapshots loaded and assumes
            // that if there are, it'll be the base snapshot
            UnloadSnapshot(ref m_ComparedSnapshot);
            UnloadSnapshot(ref m_BaseSnapshot);

            LoadedSnapshotsChanged?.Invoke();
        }

        public void Swap()
        {
            (m_BaseSnapshot, m_ComparedSnapshot) = (m_ComparedSnapshot, m_BaseSnapshot);

            LoadedSnapshotsChanged?.Invoke();
        }

        public SnapshotLoadedState GetSnapshotLoadedState(string filePath)
        {
            var isLoaded = IsOpen(filePath);
            if (!isLoaded)
                return SnapshotLoadedState.None;

            if (CompareMode)
                return Base.FullPath == filePath ? SnapshotLoadedState.LoadedBase : SnapshotLoadedState.LoadedCompare;
            else
                return SnapshotLoadedState.Loaded;

        }

        public bool IsOpen(string filePath)
        {
            return ((m_BaseSnapshot?.Valid ?? false) && PathHelpers.IsSamePath(m_BaseSnapshot?.FullPath, filePath)) ||
                ((m_ComparedSnapshot?.Valid ?? false) && PathHelpers.IsSamePath(m_ComparedSnapshot?.FullPath, filePath));
        }

        public bool ValidateName(string fileName)
        {
            return fileName.IndexOfAny(Path.GetInvalidFileNameChars()) == -1;
        }

        public bool PathLengthIsValid(string sourceFilePath, string targetFileName)
        {
            // The .snap suffix is the longest, and if we're renaming, that
            // will need changing too, so try with that.
            var filenameWithExtension = targetFileName + FileExtensionContent.SnapshotFileExtension;

            // First check the actual filename's length:
            if (System.Text.Encoding.UTF8.GetByteCount(filenameWithExtension) > k_MaxFilenameLengthBytes)
                return false;

            // Then test the full path:
            try
            {
                var targetFilePath = Path.Combine(Path.GetDirectoryName(sourceFilePath), filenameWithExtension);
                Path.GetFullPath(targetFilePath);
                return true;
            }
            catch (PathTooLongException)
            {
                return false;
            }
            catch (Exception)
            {
                return true; // Different exception, but the path wasn't too long!
            }
        }

        public bool CanRename(string sourceFilePath, string targetFileName)
        {
            var targetFilePath = Path.Combine(Path.GetDirectoryName(sourceFilePath), targetFileName + FileExtensionContent.SnapshotFileExtension);
            return !File.Exists(targetFilePath);
        }

        public bool Rename(string sourceFilePath, string targetFileName)
        {
            var targetFilePath = Path.Combine(Path.GetDirectoryName(sourceFilePath), targetFileName + FileExtensionContent.SnapshotFileExtension);
            if (File.Exists(targetFilePath))
            {
                Debug.LogError($"Can't rename {sourceFilePath} to {targetFileName}, file with the same name already exists!");
                return false;
            }

            if (IsOpen(sourceFilePath))
                Unload(sourceFilePath);

            ScreenshotsManager.SnapshotRenamed(sourceFilePath, targetFilePath);
            File.Move(sourceFilePath, targetFilePath);

            SyncSnapshotsFolder();

            return true;
        }

        public bool Import(string filePath)
        {
            using var importSnapshotEvent = MemoryProfilerAnalytics.BeginImportSnapshotEvent();

            var ret = ImportSnapshot(filePath);
            SyncSnapshotsFolder();

            return ret;
        }

        public bool Delete(string filePath)
        {
            if (IsOpen(filePath))
                Unload(filePath);

            if (!File.Exists(filePath))
                return false;

            ScreenshotsManager.SnapshotDeleted(filePath);
            File.Delete(filePath);

            SyncSnapshotsFolder();

            return true;
        }

        public void SetSnapshotsFolderDirty()
        {
            m_SnapshotFolderIsDirty = true;
        }

        public void SyncSnapshotsFolder()
        {
            if (m_Disposed)
                throw new ObjectDisposedException(nameof(SnapshotDataService));

            // Cancel any in-progress build before starting a new one. Do not Dispose here: the running
            // task may still register callbacks on the token, and its continuation already disposes the
            // CancellationTokenSource on the main thread once it completes.
            m_BuildAllSnapshotsCTS?.Cancel();

            if (m_SnapshotFolderWatcher == null)
                SetupSnapshotFolderWatcher();
            if (m_SnapshotFolderWatcher == null)
            {
                m_SnapshotFolderIsDirty = false;
                return;
            }

            // Check and store updated state
            m_SnapshotFolderWatcher.Refresh();
            // Grab a copy of the directory so that a directory change on the main thread will not bleed into the worker thread.
            var snapshotDirectory = m_SnapshotFolderWatcher.Directory;
            // Pre-declare directory as clean, because it will be once the worker is done.
            m_SnapshotFolderIsDirty = false;

            var cts = m_BuildAllSnapshotsCTS = new CancellationTokenSource();
            var mainThreadScheduler = TaskScheduler.FromCurrentSynchronizationContext();
            Task.Run(() =>
            {
                try
                {
                    return BuildSnapshotsInfo(cts.Token, snapshotDirectory, AllSnapshots);
                }
                catch (TaskCanceledException)
                {
                    // We expect a TaskCanceledException when cancelling an in-progress builder.
                    return null;
                }
                catch (Exception e)
                {
                    Debug.LogException(e);
                    return null;
                }
            }, cts.Token).ContinueWith(t =>
            {
                // Runs on the main thread. Dispose CTS and clear the field if this is still the active build.
                cts.Dispose();
                if (ReferenceEquals(m_BuildAllSnapshotsCTS, cts))
                    m_BuildAllSnapshotsCTS = null;

                // If the Task.Run was canceled before it started (rapid SyncSnapshotsFolder calls),
                // the task transitions to Canceled and t.Result would throw. Skip gracefully.
                if (t.IsCanceled || t.IsFaulted)
                    return;

                var result = t.Result;
                if (m_Disposed || result == null)
                    return;

                if (result.Equals(m_SnapshotFileListModel))
                {
                    m_SnapshotFileListModel.UpdateTimeStamp(result.SnapshotDirectoryLastWriteTimestampUtc);
                }
                else
                {
                    // Only really update if there is an actual change.
                    m_SnapshotFileListModel = result;
                    AllSnapshotsChanged?.Invoke();
                }
            }, CancellationToken.None, TaskContinuationOptions.None, mainThreadScheduler);
        }

        static CachedSnapshot LoadSnapshot(FileReader file, bool crawlManaged = true)
        {
            if (!file.HasOpenFile)
                return null;

            using var loadSnapshotEvent = MemoryProfilerAnalytics.BeginLoadSnapshotEvent();

            ProgressBarDisplay.ShowBar(string.Format("Opening snapshot: {0}", Path.GetFileNameWithoutExtension(file.FullPath)));
            CachedSnapshot cachedSnapshot = null;
            try
            {
                cachedSnapshot = new CachedSnapshot(file);
                using (s_ProcessSnapshotMarker.Auto())
                {
                    var processing = cachedSnapshot.PostProcess(crawlManaged);
                    processing.MoveNext(); //start execution

                    var status = processing.Current;
                    float progressPerStep = 1.0f / status.StepCount;
                    while (processing.MoveNext())
                    {
                        ProgressBarDisplay.UpdateProgress(status.CurrentStep * progressPerStep, status.StepStatus);
                    }
                }
                loadSnapshotEvent.SetResult(cachedSnapshot);
                return cachedSnapshot;
            }
            catch
            {
                if (cachedSnapshot != null)
                {
                    // try disposing of the snapshot, silently consume all exceptions. This is mostly there to release as much native memory as possible again.
                    try
                    {
                        cachedSnapshot.Dispose();
                    }
                    catch { }
                }
                // don't throw the exception explicitly but do a generic rethrow in order to not stomp the callstack
                throw;
            }
            // Don't let an exception prevent the progress bar from being cleared.
            // Otherwise debugging the Editor when exceptions happen becomes really annoying as it's hard to get rid of manually,
            // and also it'll muddy bug reports as people will overlook the logged Exception and report infinite opening times instead.
            finally
            {
                ProgressBarDisplay.ClearBar();
            }
        }

        void UnloadSnapshot(ref CachedSnapshot snapshot)
        {
            if (snapshot == null)
                return;
            // clear the reference
            var snap = snapshot;
            snapshot = null;
            try
            {
                // warn listeners so they can cancel and await any Tasks that might still use the snapshot
                AboutToUnloadSnapshot?.Invoke();
            }
            catch (Exception e)
            {
                // log but don't throw
                Debug.LogException(e);
            }
            finally
            {
                // Dispose of the snapshot
                snap.Dispose();
            }
            // TODO: Consider adding an unloading warning event to the snapshot itself when opening up the API
        }

        static SnapshotFileListModel BuildSnapshotsInfo(CancellationToken token, DirectoryInfo snapshotsDirectory, IReadOnlyList<SnapshotFileModel> snapshotInfos)
        {
            var snapshotsMap = snapshotInfos.ToDictionary(x => x.FullPath, x => x);

            var allSnapshots = new List<SnapshotFileModel>();
            foreach (var snapshotFile in GetSnapshotFiles(snapshotsDirectory))
            {
                if (token.IsCancellationRequested)
                    return null;
                if (!snapshotsMap.TryGetValue(snapshotFile, out var snapshotsFile))
                {
                    var builder = new SnapshotFileModelBuilder(snapshotFile);
                    snapshotsFile = builder.Build();
                }

                if (snapshotsFile != null)
                    allSnapshots.Add(snapshotsFile);
            }

            if (token.IsCancellationRequested)
                return null;

            var snapshotFileListBuilder = new SnapshotFileListModelBuilder(allSnapshots, snapshotsDirectory.LastWriteTimeUtc);
            var snapshotFileListModel = snapshotFileListBuilder.Build();
            return snapshotFileListModel;
        }

        internal static IEnumerable<string> GetSnapshotFiles(DirectoryInfo directory)
        {
            FileInfo[] filesEnum;
            try
            {
                if (!directory.Exists)
                    yield break;
                filesEnum = directory.GetFiles('*' + FileExtensionContent.SnapshotFileExtension, SearchOption.AllDirectories);
            }
            catch (DirectoryNotFoundException)
            {
                // The folder can be removed between the existence check and the enumeration.
                yield break;
            }
            catch (Exception e)
            {
                Debug.LogError($"Failed to fetch snapshots from: {directory.FullName}\n{e}");
                yield break;
            }

            foreach (var file in filesEnum)
                yield return file.FullName;
        }

        bool ImportSnapshot(string sourceFilePath)
        {
            var snapshotFolderPath = GetSnapshotFolderPath();
            var targetFilePath = Path.Combine(snapshotFolderPath, Path.GetFileNameWithoutExtension(sourceFilePath) + FileExtensionContent.SnapshotFileExtension);
            if (File.Exists(targetFilePath))
                return false;

            ScreenshotsManager.SnapshotImported(sourceFilePath, targetFilePath);

            // A background folder sync must never see the partially-copied file under its final .snap name.
            var tempFilePath = targetFilePath + ".importing";
            try
            {
                File.Copy(sourceFilePath, tempFilePath, true);
                File.Move(tempFilePath, targetFilePath);
            }
            finally
            {
                if (File.Exists(tempFilePath))
                    File.Delete(tempFilePath);
            }

            return true;
        }

        public void Dispose()
        {
            m_Disposed = true;
            // Unload without notify
            LoadedSnapshotsChanged = null;

            m_BuildAllSnapshotsCTS?.Cancel();
            m_BuildAllSnapshotsCTS?.Dispose();
            m_BuildAllSnapshotsCTS = null;

            m_SnapshotFolderWatcher?.Dispose();
            m_SnapshotFolderWatcher = null;

            EditorApplication.update -= Update;
            MemoryProfilerSettings.SnapshotStoragePathChanged -= SetupSnapshotFolderWatcher;
            UnloadAll();
        }

        public string GetSnapshotFolderPath()
        {
            if (m_SnapshotFolderWatcher != null && m_SnapshotFolderWatcher.Directory != null)
            {
                m_SnapshotFolderWatcher.Directory.Refresh();
                if (m_SnapshotFolderWatcher.Directory.Exists && m_SnapshotFolderWatcher.Directory.FullName == MemoryProfilerSettings.AbsoluteMemorySnapshotStoragePath)
                    return m_SnapshotFolderWatcher.Directory.FullName;
            }
            SetupSnapshotFolderWatcher();
            return m_SnapshotFolderWatcher != null ? m_SnapshotFolderWatcher.Directory.FullName : MemoryProfilerSettings.AbsoluteMemorySnapshotStoragePath;
        }

        string GetOrCreateSnapshotFolderPath()
        {
            var snapshotFolderPath = MemoryProfilerSettings.AbsoluteMemorySnapshotStoragePath;
            if (!Directory.Exists(snapshotFolderPath) && MemoryProfilerSettings.UsingDefaultMemorySnapshotStoragePath())
            {
                // If the path points to the default folder but doesn't exist, create it.
                // We don't create non default path folders though. As that could lead to unexpected behaviour for the User.
                Directory.CreateDirectory(snapshotFolderPath);
            }
            return snapshotFolderPath;
        }
    }
}
