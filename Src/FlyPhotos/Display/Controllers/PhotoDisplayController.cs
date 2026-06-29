#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Streams;
using FlyPhotos.Core;
using FlyPhotos.Core.Model;
using FlyPhotos.Display.ImageReading;
using FlyPhotos.Display.State;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Services;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Xaml;
using NLog;

namespace FlyPhotos.Display.Controllers;

internal partial class PhotoDisplayController
{
    public event Action<string>? CacheStatusChanged;
    public event Action<FileDisplayDetails>? FileNameOrDetailsChanged;
    public event Action? FirstPhotoLoaded;

    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    private sealed partial class PhotoCacheTier : IDisposable
    {
        public readonly ConcurrentStack<int>            Queue    = new();
        public readonly AutoResetEvent                  Signal   = new(false);
        public readonly ConcurrentDictionary<int, byte> InFlight = new();
        public readonly ConcurrentDictionary<int, byte> Done     = new();

        public void Dispose() => Signal.Dispose();
    }

    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _previewTaskThrottler = new(Environment.ProcessorCount);
    private readonly SemaphoreSlim _hqTaskThrottler = new(Environment.ProcessorCount);
    private readonly SemaphoreSlim _diskCacheTaskThrottler = new(Environment.ProcessorCount);

    private readonly TaskCompletionSource<bool> _firstPhotoLoadedTcs = new();
    private Photo _firstPhoto;

    // Immutable-snapshot field. Written only on the UI thread (initial population + DeleteCurrentPhoto).
    // Read on ThreadPool threads (UpdateCacheProgress, ThumbNailController.RedrawThumbNailsIfNeeded).
    // volatile ensures ThreadPool threads always see the latest reference; the list itself is never
    // mutated after assignment, so readers that capture the reference can iterate without a lock.
    private volatile IReadOnlyList<int> _sortedPhotoKeys = Array.Empty<int>();
    private readonly ConcurrentDictionary<int, Photo> _photos = [];

    private readonly PhotoCacheTier       _previewTier    = new();
    private readonly PhotoCacheTier       _hqTier         = new();
    private readonly ConcurrentStack<int> _diskCacheQueue = new();
    private readonly ManualResetEvent     _diskCacheSignal = new(false);

    // Reused across SyncCacheTier calls — only touched on the UI/STA thread.
    private readonly HashSet<int> _syncKeysToKeep = new();

    private volatile int _keyPressCounter;
    private const int ContinuousPressThreshold = 1;

    private readonly CanvasAnimatedControl _d2dCanvas;
    private readonly ICanvasController _canvasController;
    private readonly IThumbnailController _thumbNailController;
    private readonly PhotoSessionState _photoSessionState;

    private volatile bool _initialFileListingCompleted = false;

    // Slideshow shuffle support — only populated while slideshow is active with random order.
    private List<int>? _shuffleList;
    private int _shufflePosition = -1;

    public PhotoDisplayController(CanvasAnimatedControl d2dCanvas, ICanvasController canvasController, IThumbnailController thumbNailController,
        PhotoSessionState photoSessionState)
    {
        _d2dCanvas = d2dCanvas;
        _canvasController = canvasController;
        _thumbNailController = thumbNailController;
        _photoSessionState = photoSessionState;
        _thumbNailController.SetPhotosReference(_photos);
        _thumbNailController.SetPreviewDoneKeysReference(_previewTier.Done);
        _thumbNailController.SetSortedPhotoKeysProvider(() => _sortedPhotoKeys);
        _firstPhoto = Photo.Empty();

        var thread = new Thread(() => { DoStartupActivities(_photoSessionState.FirstPhotoPath, _cts.Token); });
        thread.SetApartmentState(ApartmentState.STA); // This is needed for COM interaction.
        thread.Start();
    }


    private async Task SetSourceAsync(Photo photo, DisplayLevel displayLevel)
    {
        await _canvasController.SetSource(photo, displayLevel);
        UpdateFileNameAndDetails();
    }

    public async Task LoadFirstPhoto()
    {
        ImageReader.Initialize(_d2dCanvas);

        _firstPhoto = new Photo(_photoSessionState.FirstPhotoPath);
        bool continueLoadingHq = await _firstPhoto.LoadPreviewFirstPhoto(_d2dCanvas);

        // The open-zoom animation begins on the FIRST SetSource below. Arm the completion wait now
        // so the W2D subscribe is enqueued (FIFO) before that SetSource installs/starts the animation.
        Task openZoomAnimation = AppConfig.Settings.OpenExitZoom
            ? _canvasController.WaitForPanZoomAnimationAsync(Constants.PanZoomAnimationDurationNormal * 2)
            : Task.CompletedTask;

        if (continueLoadingHq)
        {
            await SetSourceAsync(_firstPhoto, DisplayLevel.Preview);
            await _firstPhoto.LoadHqFirstPhoto(_d2dCanvas);
        }

        await SetSourceAsync(_firstPhoto, DisplayLevel.Hq);

        // Wait for the actual animation to finish rather than a fixed delay; already-complete is a no-op.
        await openZoomAnimation;
        _firstPhotoLoadedTcs.SetResult(true);
    }

    private void DoStartupActivities(string selectedFilePath, CancellationToken token)
    {
        try
        {
            // Secondary instances only display the single opened image.
            // No folder or Explorer-window discovery is performed.
            IReadOnlyList<string> files = AppConfig.Volatile.IsSecondaryInstance ?
                [selectedFilePath] :
                FileDiscovery.DiscoverFiles(selectedFilePath, _photoSessionState.FlyLaunchedExternally,
                    AppConfig.Settings.SlideshowIncludeSubfolders);


            _photoSessionState.PhotosCount = files.Count;

            var keys = new List<int>(files.Count);
            for (int i = 0; i < files.Count; i++)
            {
                keys.Add(i);
                _photos[i] = new Photo(files[i]);
            }
            _sortedPhotoKeys = keys; // publish the fully populated list atomically

            _firstPhotoLoadedTcs.Task.Wait(token);

            var currentDisplayIndex = FileDiscovery.FindSelectedFileIndex(selectedFilePath, files);
            // In the starting Keys and Index will be same as the keys are continous.
            _photoSessionState.SetCurrentPhotoKeyAndListPosition(currentDisplayIndex, currentDisplayIndex);

            _photos[_photoSessionState.CurrentPhotoKey] = _firstPhoto;
            _hqTier.Done[_photoSessionState.CurrentPhotoKey] = 0;
            _firstPhoto = Photo.Empty(); // release redundant field reference; _photos owns it now

            _initialFileListingCompleted = true;

            UpdateCacheLists();
            UpdateFileNameAndDetails();

            FirstPhotoLoaded?.Invoke();

            // Secondary instances skip all background caching threads.
            if (AppConfig.Volatile.IsSecondaryInstance) return;

            var previewCachingThread = new Thread(() => PreviewCacheBuilderDoWork(_cts.Token))
                { IsBackground = true, Name = "PreviewCacheBuilder" };
            previewCachingThread.Start();
            var hqCachingThread = new Thread(() => HqImageCacheBuilderDoWork(_cts.Token))
                { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "HqCacheBuilder" };
            hqCachingThread.Start();
            var previewDiskCachingThread = new Thread(() => PreviewDiskCacherDoWork(_cts.Token))
                { IsBackground = true, Name = "DiskCacheBuilder" };
            previewDiskCachingThread.Start();
        }
        catch (Exception ex)
        {
            Logger.Error(ex);
        }
    }

    private void PreviewCacheBuilderDoWork(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (_previewTier.Queue.IsEmpty)
                {
                    // Preview queue is empty — hand off to the disk-cache thread, which writes
                    // the just-loaded previews (Origin.Disk) to the SQLite thumbnail store.
                    _diskCacheSignal.Set();
                    WaitHandle.WaitAny([_previewTier.Signal, token.WaitHandle]);
                    if (token.IsCancellationRequested) break;
                    _diskCacheSignal.Reset();
                }

                if (!_previewTier.Queue.TryPop(out var item)) continue;

                _previewTaskThrottler.Wait(token);

                _ = Task.Run(() => LoadPreviewAsync(item), token);
            }
        }
        catch (OperationCanceledException) { } // Expected on shutdown.
        //Logger.Info("Preview Caching thread has shut down gracefully.");
    }

    private void HqImageCacheBuilderDoWork(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (_hqTier.Queue.IsEmpty || IsContinuousKeyPress())
                {
                    WaitHandle.WaitAny([_hqTier.Signal, token.WaitHandle]);
                    if (token.IsCancellationRequested) break;
                }

                if (!_hqTier.Queue.TryPop(out var item)) continue;

                _hqTaskThrottler.Wait(token);

                _ = Task.Run(() => LoadHqAsync(item), token);
            }
        }
        catch (OperationCanceledException) { } // Expected on shutdown.
        //Logger.Info("HQ Image Caching thread has shut down gracefully.");
    }

    private void PreviewDiskCacherDoWork(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                WaitHandle.WaitAny([_diskCacheSignal, token.WaitHandle]);
                if (token.IsCancellationRequested) break;

                if (_diskCacheQueue.IsEmpty)
                {
                    _diskCacheSignal.Reset();
                    continue;
                }

                if (!_diskCacheQueue.TryPop(out var key)) continue;

                _diskCacheTaskThrottler.Wait(token);

                _ = Task.Run(() => DiskCachePreviewAsync(key), token);
            }
        }
        catch (OperationCanceledException) { } // Expected on shutdown.
        //Logger.Info("Preview Disk Caching thread has shut down gracefully.");
    }

    private void UpgradeImageIfNeeded(Photo photo, DisplayLevel fromDisplayState,
        DisplayLevel toDisplayState)
    {
        if (_photoSessionState.CurrentDisplayLevel == fromDisplayState)
            _d2dCanvas.DispatcherQueue.TryEnqueue(() =>
            {
                _ = SetSourceAsync(photo, toDisplayState);
            });
    }


    private async Task LoadPreviewAsync(int key)
    {
        try
        {
            _previewTier.InFlight[key] = 0;
            if (!_photos.TryGetValue(key, out var photo)) return;
            await photo.LoadPreview(_d2dCanvas);
            _previewTier.Done[key] = 0;
            _previewTier.InFlight.Remove(key, out _);
            if (photo.Preview?.Origin == Origin.Disk) _diskCacheQueue.Push(key);
            if (_photoSessionState.CurrentPhotoKey == key)
                UpgradeImageIfNeeded(photo, DisplayLevel.PlaceHolder, DisplayLevel.Preview);
            _thumbNailController.RedrawThumbNailsIfNeeded(key);
            UpdateCacheProgress();
        }
        finally { _previewTaskThrottler.Release(); }
    }

    private async Task LoadHqAsync(int key)
    {
        try
        {
            _hqTier.InFlight[key] = 0;
            if (!_photos.TryGetValue(key, out var photo)) return;
            await photo.LoadHq(_d2dCanvas);
            _hqTier.Done[key] = 0;
            _hqTier.InFlight.Remove(key, out _);
            if (_photoSessionState.CurrentPhotoKey == key)
                UpgradeImageIfNeeded(photo, DisplayLevel.Preview, DisplayLevel.Hq);
        }
        finally { _hqTaskThrottler.Release(); }
    }

    private async Task DiskCachePreviewAsync(int key)
    {
        try
        {
            if (_previewTier.Done.ContainsKey(key) &&
                _photos.TryGetValue(key, out var image) &&
                image.Preview?.Origin == Origin.Disk)
            {
                var (actualWidth, actualHeight) = image.GetActualSize();
                await DiskCacherWithSqlite.Instance.PutInCache(image.FilePath, image.Preview.Bitmap,
                    (int)Math.Round(actualWidth), (int)Math.Round(actualHeight), image.Preview.Rotation);
            }
        }
        finally { _diskCacheTaskThrottler.Release(); }
    }

    private void UpdateCacheLists()
    {
        if (_photos.IsEmpty)
        {
            _hqTier.Done.Clear();
            _previewTier.Done.Clear();
            return;
        }
        var currentKey = _photoSessionState.CurrentPhotoKey;
        int currentPos = _photoSessionState.CurrentPhotoListPosition;

        if (currentPos < 0)
        {
            Logger.Warn($"Current photo key {currentKey} not found in key list. Aborting cache update.");
            return;
        }

        List<int> desiredHqKeys, desiredPreviewKeys;
        if (_shuffleList != null)
        {
            desiredHqKeys      = FindShuffleNeighborKeys(AppConfig.Settings.CacheSizeOneSideHqImages);
            desiredPreviewKeys = FindShuffleNeighborKeys(AppConfig.Settings.CacheSizeOneSidePreviews);
        }
        else
        {
            desiredHqKeys      = FindNeighborKeys(currentPos, AppConfig.Settings.CacheSizeOneSideHqImages);
            desiredPreviewKeys = FindNeighborKeys(currentPos, AppConfig.Settings.CacheSizeOneSidePreviews);
        }
        SyncCacheTier(desiredHqKeys,      _hqTier,      p => p.DisposeHqOnly());
        SyncCacheTier(desiredPreviewKeys, _previewTier, p => p.DisposePreviewOnly());
    }

    private List<int> FindShuffleNeighborKeys(int cacheSizeOneSide)
    {
        var list = _shuffleList!;
        var desiredKeys = new List<int>(cacheSizeOneSide * 2 + 1);
        for (int i = cacheSizeOneSide; i >= 1; i--)
        {
            int nextPos = _shufflePosition + i;
            if (nextPos < list.Count)
                desiredKeys.Add(list[nextPos]);

            int prevPos = _shufflePosition - i;
            if (prevPos >= 0)
                desiredKeys.Add(list[prevPos]);
        }
        if (_shufflePosition >= 0 && _shufflePosition < list.Count)
            desiredKeys.Add(list[_shufflePosition]);
        return desiredKeys;
    }

    private void SyncCacheTier(List<int> desiredKeys, PhotoCacheTier tier, Action<Photo> disposeAction)
    {
        _syncKeysToKeep.Clear();
        _syncKeysToKeep.UnionWith(desiredKeys);

        foreach (int key in tier.Done.Keys)
            if (!_syncKeysToKeep.Contains(key))
            {
                if (_photos.TryGetValue(key, out var photo))
                    disposeAction(photo);
                tier.Done.TryRemove(key, out _);
            }

        tier.Queue.Clear();
        foreach (int key in desiredKeys)
            if (!tier.Done.ContainsKey(key) && !tier.InFlight.ContainsKey(key))
                tier.Queue.Push(key);
    }

    private List<int> FindNeighborKeys(int currentPosition, int cacheSizeOneSide)
    {
        var keys = _sortedPhotoKeys;
        var desiredKeys = new List<int>(cacheSizeOneSide * 2 + 1);
        for (int i = cacheSizeOneSide; i >= 1; i--)
        {
            int nextPos = currentPosition + i;
            if (nextPos < keys.Count)
                desiredKeys.Add(keys[nextPos]);

            int prevPos = currentPosition - i;
            if (prevPos >= 0)
                desiredKeys.Add(keys[prevPos]);
        }
        desiredKeys.Add(keys[currentPosition]);
        return desiredKeys;
    }

    private void UpdateFileNameAndDetails()
    {
        try
        {
            var initialFileListingCompleted = _initialFileListingCompleted;

            var currentKey = _photoSessionState.CurrentPhotoKey;

            Photo? photo;
            if (initialFileListingCompleted)
                _photos.TryGetValue(currentKey, out photo);
            else
                photo = _firstPhoto;

            if (photo == null) return;

            string? positionText = null;
            var fileName = Path.GetFileName(photo.FilePath);
            string? dimensionText = null;

            if (initialFileListingCompleted)
            {
                var currentPosition = _photoSessionState.CurrentPhotoListPosition;
                if (currentPosition < 0) return;
                var totalFileCount = _sortedPhotoKeys.Count;
                positionText = $"[{currentPosition + 1}/{totalFileCount}]";
            }

            var hideDimension = !AppConfig.Settings.ShowImageDimensions ||
                                 _photoSessionState.CurrentDisplayLevel == DisplayLevel.PlaceHolder ||
                                 photo.IsVector ||
                                 photo.IsErrorScreen(_photoSessionState.CurrentDisplayLevel);

            if (!hideDimension)
            {
                var dimension = photo.GetActualSize();
                dimensionText = $"({dimension.Item1} x {dimension.Item2})";
            }

            FileNameOrDetailsChanged?.Invoke(new FileDisplayDetails(positionText, fileName, dimensionText));
        }
        catch (Exception ex)
        {
            Logger.Error(ex);
        }
    }

    public void RefreshFileNameAndDetails()
    {
        UpdateFileNameAndDetails();
    }

    private void UpdateCacheProgress()
    {
        var currentKey = _photoSessionState.CurrentPhotoKey;
        int currentPosition = _photoSessionState.CurrentPhotoListPosition;
        if (currentPosition < 0) return;
        var keys = _sortedPhotoKeys;
        var totalFileCount = keys.Count;
        var noOfFilesOnLeft = currentPosition;
        var noOfFilesOnRight = totalFileCount - 1 - currentPosition;
        int noOfCachedItemsOnLeft = 0;
        int noOfCachedItemsOnRight = 0;

        foreach (int key in _previewTier.Done.Keys)
        {
            if (key < currentKey)
                noOfCachedItemsOnLeft++;
            else if (key > currentKey)
                noOfCachedItemsOnRight++;
        }
        var cacheProgressStatus = $"{noOfCachedItemsOnLeft}/{noOfFilesOnLeft} < Cache > {noOfCachedItemsOnRight}/{noOfFilesOnRight}";
        CacheStatusChanged?.Invoke(cacheProgressStatus);
    }

    public async Task CopyFileToClipboardAsync()
    {
        try
        {
            if (!_photos.TryGetValue(_photoSessionState.CurrentPhotoKey, out var photo)) return;
            var filePath = photo.FilePath;

            if (!File.Exists(filePath)) return;

            var dataPackage = new DataPackage();

            // 1. FILE REFERENCE (with hidden/system file bypass)
            var sourceFile = await StorageOps.GetStorageFileOrVirtualFile(filePath);
            dataPackage.SetStorageItems((List<IStorageItem>)[sourceFile]);

            // 2. IN-MEMORY BITMAP (for paste-as-image targets)
            var canvasBitmap = _photoSessionState.CurrentDisplayLevel switch
            {
                DisplayLevel.Hq => photo.Hq?.Bitmap,
                DisplayLevel.Preview => photo.Preview?.Bitmap,
                _ => null
            };
            if (canvasBitmap != null)
            {
                var streamReference = await GetCanvasBitmapAsAccessStream(canvasBitmap);
                dataPackage.SetBitmap(streamReference);
            }

            // 3. Set Everything to Clipboard
            Clipboard.SetContent(dataPackage);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to copy file to clipboard.");
        }
    }

    private static async Task<RandomAccessStreamReference> GetCanvasBitmapAsAccessStream(CanvasBitmap canvasBitmap)
    {
        // NOTE: memoryStream is intentionally NOT disposed here.
        // RandomAccessStreamReference holds a COM reference to the stream, and the
        // clipboard reads from it lazily at paste-time (e.g. when the user pastes
        // into Word or Paint). Disposing early would corrupt the paste.
        // The WinRT runtime releases it when the clipboard content is replaced.
        var memoryStream = new InMemoryRandomAccessStream();
        await canvasBitmap.SaveAsync(memoryStream, CanvasBitmapFileFormat.Png);
        memoryStream.Seek(0);
        var streamReference = RandomAccessStreamReference.CreateFromStream(memoryStream);
        return streamReference;
    }

    public async Task Fly(NavDirection direction)
    {
        Interlocked.Increment(ref _keyPressCounter);
        var keys = _sortedPhotoKeys;
        if (keys.Count <= 1) return;
        int currentPosition = _photoSessionState.CurrentPhotoListPosition;
        if (currentPosition < 0) return; // TODO Should not happen if state is consistent
        int newPosition = currentPosition + (direction == NavDirection.Next ? 1 : -1);
        if (newPosition < 0 || newPosition >= keys.Count) return;
        int newKey = keys[newPosition];
        await FlyTo(newKey, newPosition, false);
    }

    public async Task FlyToFirst()
    {
        var keys = _sortedPhotoKeys;
        if (keys.Count <= 1) return;
        await FlyTo(keys[0], 0, true);
    }

    public async Task FlyToLast()
    {
        var keys = _sortedPhotoKeys;
        if (keys.Count <= 1) return;
        await FlyTo(keys[^1], keys.Count - 1, true);
    }

    public async Task FlyBy(int shiftBy)
    {
        var keys = _sortedPhotoKeys;
        if (keys.Count <= 1) return;
        int currentPosition = _photoSessionState.CurrentPhotoListPosition;
        if (currentPosition < 0) return;
        int newPosition = Math.Clamp(currentPosition + shiftBy, 0, keys.Count - 1);
        await FlyTo(keys[newPosition], newPosition, true);
    }

    private async Task FlyTo(int toKey, int toPosition, bool triggerHqCaching)
    {
        if (!_photos.ContainsKey(toKey)) return;

        _photoSessionState.SetCurrentPhotoKeyAndListPosition(toKey, toPosition);

        await DisplayPhotoAtKey(_photoSessionState.CurrentPhotoKey, triggerHqCaching);
    }

    public bool CanDeleteCurrentPhoto()
    {
        if (_sortedPhotoKeys.Count == 0) return false;
        if (IsContinuousKeyPress()) return false;
        if (_photoSessionState.CurrentDisplayLevel != DisplayLevel.Hq) return false;
        return true;
    }
    public async Task<DeleteResult> DeleteCurrentPhoto()
    {
        // --- Step 1: Guard Clauses and State Capture ---
        var keyToDelete = _photoSessionState.CurrentPhotoKey;
        int currentPosition = _photoSessionState.CurrentPhotoListPosition;
        // Safety check: If the current key isn't in our sorted list, something is wrong.
        if (currentPosition < 0)
        {
            Logger.Error($"Inconsistent state: Could not find key {keyToDelete} in sorted list during deletion.");
            return new DeleteResult(false, false, "App - Inconsistent State");
        }

        if (!_photos.TryGetValue(keyToDelete, out var photo))
        {
            Logger.Error($"DeleteFileFromDiskAsync failed: Key {keyToDelete} not found in the collection.");
            return new DeleteResult(false, false, "App - Inconsistent State");
        }

        var delResult = await StorageOps.DeleteFileFromDisk(photo.FilePath);
        if (!delResult.DeleteSuccess) return delResult;

        // --- Step 2: Determine the Next Photo to Display ---
        var currentKeys = _sortedPhotoKeys; // capture snapshot before mutating
        int nextPosition = (currentPosition >= currentKeys.Count - 1) ? currentPosition - 1 : currentPosition;

        // --- Step 3: Remove the Photo from All In-Memory Collections ---
        _photos.TryRemove(keyToDelete, out var deletedPhoto);
        // Build a new immutable snapshot with the deleted entry removed, then publish atomically.
        // ThreadPool readers that captured the old reference continue to see a consistent (stale) list;
        // they will pick up the new snapshot on their next volatile read.
        var updatedKeys = new List<int>(currentKeys);
        updatedKeys.RemoveAt(currentPosition);
        _sortedPhotoKeys = updatedKeys;
        _hqTier.Done.TryRemove(keyToDelete, out _);
        _previewTier.Done.TryRemove(keyToDelete, out _);

        // Keep shuffle list consistent with the deletion.
        if (_shuffleList != null)
        {
            int shuffleIdx = _shuffleList.IndexOf(keyToDelete);
            if (shuffleIdx >= 0)
            {
                _shuffleList.RemoveAt(shuffleIdx);
                if (shuffleIdx < _shufflePosition)
                    _shufflePosition--;
                _shufflePosition = Math.Clamp(_shufflePosition, 0, Math.Max(0, _shuffleList.Count - 1));
            }
        }

        // --- Step 4: Navigate to the New Photo or Handle Empty State ---
        if (updatedKeys.Count > 0)
        {
            // In slideshow shuffle mode, navigate to the current shuffle position's photo
            // (which is now the photo after the deleted one in the shuffle list).
            int nextKey, nextPos;
            if (_shuffleList != null && _shuffleList.Count > 0)
            {
                nextKey = _shuffleList[_shufflePosition];
                nextPos = -1;
                for (int i = 0; i < updatedKeys.Count; i++) { if (updatedKeys[i] == nextKey) { nextPos = i; break; } }
                if (nextPos < 0) { nextKey = updatedKeys[nextPosition]; nextPos = nextPosition; }
            }
            else
            {
                nextKey = updatedKeys[nextPosition];
                nextPos = nextPosition;
            }
            await FlyTo(nextKey, nextPos, true);

            // --- Step 5: Clean Up Resources ---
            deletedPhoto?.Dispose();

            return new DeleteResult(true, false);
        }
        else
        {
            // TODO - Cleanup properly. If we call dispose now, the zoom out animation during
            // app close will crash as the draw call will try to display disposed canvas bitmaps.
            return new DeleteResult(true, true);
        }
    }

    public async Task Brake()
    {
        var currentKey = _photoSessionState.CurrentPhotoKey;
        if (_photoSessionState.CurrentDisplayLevel != DisplayLevel.Hq
            && _hqTier.Done.ContainsKey(currentKey)
            && _photos.TryGetValue(currentKey, out var hqPhoto))
            await SetSourceAsync(hqPhoto, DisplayLevel.Hq);
        _hqTier.Signal.Set();
        _keyPressCounter = 0;
    }

    private async Task DisplayPhotoAtKey(int key, bool triggerHqCaching)
    {
        if (!_photos.TryGetValue(key, out var photo)) return;

        if (!IsContinuousKeyPress() && _hqTier.Done.ContainsKey(key))
            await SetSourceAsync(photo, DisplayLevel.Hq);
        else if (_previewTier.Done.ContainsKey(key))
            await SetSourceAsync(photo, DisplayLevel.Preview);
        else
            await SetSourceAsync(photo, DisplayLevel.PlaceHolder);

        UpdateCacheLists();

        UpdateCacheProgress();

        _previewTier.Signal.Set();
        if (triggerHqCaching)
            _hqTier.Signal.Set();
    }

    private bool IsContinuousKeyPress()
    {
        return _keyPressCounter > ContinuousPressThreshold;
    }


    public void InitShuffle()
    {
        var keys = _sortedPhotoKeys;
        var list = new List<int>(keys);
        var rng = new Random();
        for (int i = list.Count - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
        // Start from the current photo so it isn't immediately skipped.
        int currentKey = _photoSessionState.CurrentPhotoKey;
        int idx = list.IndexOf(currentKey);
        if (idx > 0)
        {
            // Rotate so currentKey is at position 0.
            var head = list.GetRange(idx, list.Count - idx);
            var tail = list.GetRange(0, idx);
            list = [.. head, .. tail];
        }
        _shuffleList = list;
        _shufflePosition = 0;
    }

    public void ClearShuffle()
    {
        _shuffleList = null;
        _shufflePosition = -1;
        // Rebuild the sorted-position cache immediately so the first post-slideshow navigation
        // finds neighboring photos already cached.
        UpdateCacheLists();
        _previewTier.Signal.Set();
    }

    public async Task<bool> FlySlideshow()
    {
        var keys = _sortedPhotoKeys;
        if (keys.Count <= 1) return false;

        if (_shuffleList != null)
        {
            // Advance through the shuffled list.
            int next = _shufflePosition + 1;
            if (next >= _shuffleList.Count)
            {
                if (!AppConfig.Settings.SlideshowLoop) return false;
                InitShuffle(); // reshuffle
                next = 1; // skip the current (already displayed) head
                if (next >= _shuffleList.Count) next = 0;
            }
            _shufflePosition = next;
            int key = _shuffleList[_shufflePosition];
            if (!_photos.ContainsKey(key)) return false;
            int pos = -1;
            for (int i = 0; i < keys.Count; i++) { if (keys[i] == key) { pos = i; break; } }
            await FlyTo(key, pos, true);
        }
        else
        {
            // Sequential advance.
            int currentPosition = _photoSessionState.CurrentPhotoListPosition;
            if (currentPosition < 0) return false;
            int newPosition = currentPosition + 1;
            if (newPosition >= keys.Count)
            {
                if (!AppConfig.Settings.SlideshowLoop) return false;
                newPosition = 0;
            }
            await FlyTo(keys[newPosition], newPosition, true);
        }
        return true;
    }

    public void SyncShufflePositionToCurrentPhoto()
    {
        if (_shuffleList == null) return;
        int currentKey = _photoSessionState.CurrentPhotoKey;
        int idx = _shuffleList.IndexOf(currentKey);
        if (idx >= 0) _shufflePosition = idx;
    }

    // Manual navigation during an active shuffled slideshow: moves through the shuffle list.
    // Falls back to normal Fly() when no shuffle is active.
    public async Task FlySlideshowManual(NavDirection direction)
    {
        if (_shuffleList == null)
        {
            await Fly(direction);
            return;
        }

        Interlocked.Increment(ref _keyPressCounter);

        int next = _shufflePosition + (direction == NavDirection.Next ? 1 : -1);
        if (next < 0 || next >= _shuffleList.Count) return;

        _shufflePosition = next;
        int key = _shuffleList[_shufflePosition];
        if (!_photos.ContainsKey(key)) return;

        var keys = _sortedPhotoKeys;
        int pos = -1;
        for (int i = 0; i < keys.Count; i++) { if (keys[i] == key) { pos = i; break; } }
        if (pos < 0) return;

        await FlyTo(key, pos, false);
    }

    // Pre-warms the next slideshow photo into the preview cache so it's ready when the timer fires.
    public void PreWarmNextSlideshowPhoto()
    {
        int nextKey = -1;
        if (_shuffleList != null)
        {
            int next = _shufflePosition + 1;
            if (next < _shuffleList.Count)
                nextKey = _shuffleList[next];
            else if (AppConfig.Settings.SlideshowLoop && _shuffleList.Count > 0)
                nextKey = _shuffleList[0];
        }
        else
        {
            var keys = _sortedPhotoKeys;
            int currentPos = _photoSessionState.CurrentPhotoListPosition;
            int next = currentPos + 1;
            if (next < keys.Count)
                nextKey = keys[next];
            else if (AppConfig.Settings.SlideshowLoop && keys.Count > 0)
                nextKey = keys[0];
        }

        if (nextKey >= 0 && !_previewTier.Done.ContainsKey(nextKey) && !_previewTier.InFlight.ContainsKey(nextKey))
        {
            _previewTier.Queue.Push(nextKey);
            _previewTier.Signal.Set();
        }
    }

    public bool IsSinglePhoto()
    {
        return _photos.Count <= 1;
    }

    public string GetFullPathCurrentFile()
    {
        return _photos[_photoSessionState.CurrentPhotoKey].FilePath;
    }

    public void Dispose()
    {
        _cts.Cancel();
        _firstPhotoLoadedTcs.TrySetCanceled();
        _previewTier.Signal.Set();
        _hqTier.Signal.Set();
        _diskCacheSignal.Set();

        // TODO, sort of wait for the three workers or the GetFileList thread to exit before
        // proceeding with disposing everything.
        _cts.Dispose();
        _previewTaskThrottler.Dispose();
        _hqTaskThrottler.Dispose();
        _diskCacheTaskThrottler.Dispose();

        _previewTier.Dispose();
        _hqTier.Dispose();
        _diskCacheSignal.Dispose();

        Logger.Info("PhotoDisplayController disposed.");
    }
}
