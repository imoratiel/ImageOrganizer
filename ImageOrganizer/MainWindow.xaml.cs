using ImageOrganizer.Classes;
using ImageOrganizer.Model;
using ImageOrganizer.Repositories;
using Microsoft.Extensions.Configuration;
using NLog;
using Notification.Wpf;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net.Cache;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Imaging;

namespace ImageOrganizer
{
    /// <summary>
    /// Interaction logic for MainWindow.xaml
    /// </summary>
    public partial class MainWindow : Window
    {
        private static Logger logger = LogManager.GetCurrentClassLogger();
        private string CurrentFolder = "";
        private string CurrentFile = null;
        private List<FolderItem> folderItems = new List<FolderItem>();                
        private NotificationManager notificationManager;
        private FileActionRepository fileActionRepository;
        private string LastFileHash =null;
        private string LastFilePath = null;

        // Similar photos group
        private SimilarPhotoDetector similarPhotoDetector;
        private readonly ObservableCollection<SimilarPhotoItem> groupItems = new ObservableCollection<SimilarPhotoItem>();
        private CancellationTokenSource groupCancellation;
        private bool suppressGroupSelection = false;
        // Group view: mosaic of the whole group, or one photo of it shown large (imgMain)
        private bool groupPhotoEnlarged = false;
        private bool groupTruncated = false;

        // Loading state (photo load/rotate and similar photos search run in the background)
        private int imageLoadVersion = 0;
        private bool isLoadingImage = false;
        private bool isSearchingGroup = false;
        private UniformGrid mosaicPanel;
        private bool IsGroupActive => GroupPanel.Visibility == Visibility.Visible && groupItems.Count > 1;

        public IConfiguration Configuration { get; private set; }

        public enum RotateFlip { left = 0, right = 1 }

        public MainWindow(IConfiguration configuration, FileActionDbContext dbContext)
        {
            InitializeComponent();            

            Initialize(configuration, dbContext);

            // Not the whole table (fileActionRepository.Print()): with tens of thousands of rows it slows startup a lot
            logger.Debug(string.Format("Action table rows: {0}", dbContext.FileAction.Count()));
        }

        public void Initialize(IConfiguration configuration, FileActionDbContext dbContext)
        {
            this.notificationManager = new NotificationManager();
            this.Configuration = configuration;

            similarPhotoDetector = new SimilarPhotoDetector(SimilarityOptions.FromConfiguration(configuration));
            ListSimilar.ItemsSource = groupItems;
            // Before any folder is scanned, so the Checked handler has nothing to reload yet
            toggleGroupSimilar.IsChecked = similarPhotoDetector.Options.Enabled;

            fileActionRepository = new FileActionRepository(dbContext);

            List<FileAction> ScannedFolders = fileActionRepository.GetScannedFolders();
            foreach (FileAction item in ScannedFolders)
            {
                AddFolderToCombobox(item.source);
            }
            FileAction lastFolder = ScannedFolders.LastOrDefault();
            if(lastFolder != null)
            {
                ScanFolder(lastFolder.source);
            }
        }

        #region EVENTS
        private void ButtonScanFolder_Click(object sender, RoutedEventArgs e)
        {
            if (CbdFolder.SelectedItem is FolderItem folder)
            {
                ScanFolder(folder.Path);
            }
        }
        private void ButtonAddFolder_Click(object sender, RoutedEventArgs e)
        {
            System.Windows.Forms.FolderBrowserDialog fbd = new System.Windows.Forms.FolderBrowserDialog();
            System.Windows.Forms.DialogResult result = fbd.ShowDialog();

            if (result == System.Windows.Forms.DialogResult.OK && !string.IsNullOrWhiteSpace(fbd.SelectedPath))
            {
                AddFolderToCombobox(fbd.SelectedPath);
            }
        }
        private async void ButtonRotate_Click(object sender, RoutedEventArgs e)
        {
            if (CurrentFile == null)
                return;

            string file = CurrentFile;
            System.Windows.Controls.Button obj = sender as System.Windows.Controls.Button;
            RotateFlip direction = obj.Name == "btnRotateLeft" ? RotateFlip.left : RotateFlip.right;

            // Re-encoding a full-size photo takes a while: do it in the background with the loading overlay
            SetImageLoading(true, string.Format("Rotating {0}…", Path.GetFileName(file)));
            try
            {
                await Task.Run(() => RotateImageFile(file, direction));
            }
            catch (Exception ex)
            {
                SetImageLoading(false);
                ShowErrorMessage(String.Format("Error rotating file {0}: {1}", file, ex.Message));
                return;
            }
            await LoadImageAsync(file, false);
            RefreshGroupThumbnail(file);
        }
        private void ButtonOpen_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process p = new Process();
                p.StartInfo = new ProcessStartInfo(CurrentFile)
                {
                    UseShellExecute = true
                };
                p.Start();
            }
            catch (Exception ex)
            {
                ShowErrorMessage(String.Format("Error deleting file {0}: {1}", CurrentFile, ex.Message));
            }
        }

        private void ButtonDelete_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                File.Delete(CurrentFile);

                ScanFolder(CurrentFolder);
            }
            catch (Exception ex)
            {
                ShowErrorMessage(String.Format("Error openning file {0}: {1}", CurrentFile, ex.Message));
            }
        }

        private void BtnMoveImageToFolder_Click(object sender, RoutedEventArgs e)
        {
            System.Windows.Controls.Button obj = sender as System.Windows.Controls.Button;

            try
            {
                string selectedFolder = obj.Content.ToString();
                bool overwriteFileIfExists = toggleFileExists.IsChecked.GetValueOrDefault();
                if (IsGroupActive)
                {
                    MoveGroupToFolder(selectedFolder, overwriteFileIfExists);
                }
                else
                {
                    MoveImageToFolder(selectedFolder, overwriteFileIfExists);
                }
            }
            catch (Exception ex)
            {
                ShowErrorMessage(ex.Message);
            }
        }
        private void ButtonSkip_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                SkipFile(CurrentFile);
                LoadNextImage(CurrentFolder);
            }
            catch (Exception ex)
            {
                ShowErrorMessage(ex.Message);
            }
        }
        private void ButtonUndo_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                FileAction lastAction = fileActionRepository.GetLastItem();
                if(lastAction != null)
                {
                    switch (lastAction.actionType)
                    {
                        case ActionType.Move:
                            // A group move is undone as a whole (all rows sharing the BatchId)
                            List<FileAction> moves = fileActionRepository.GetBatch(lastAction);
                            try
                            {
                                foreach (FileAction move in moves)
                                {
                                    File.Move(move.destination, move.source);
                                    fileActionRepository.RemoveItem(move);
                                }
                            }
                            finally
                            {
                                LoadNextImage(CurrentFolder);
                            }
                            if (moves.Count > 1)
                            {
                                ShowMoveMessage(string.Format("{0} files moved back", moves.Count));
                            }
                            break;
                        case ActionType.Delete:
                            fileActionRepository.RemoveLastItem();
                            break;
                        case ActionType.RoteteRight:
                            if (File.Exists(lastAction.destination))
                            {
                                RotateImage(lastAction.destination, RotateFlip.left);
                            }
                            fileActionRepository.RemoveLastItem();
                            break;
                        case ActionType.RotateLeft:
                            if (File.Exists(lastAction.destination))
                            {
                                RotateImage(CurrentFile, RotateFlip.left);
                            }                                
                            fileActionRepository.RemoveLastItem();
                            break;
                        case ActionType.Skip:
                            fileActionRepository.RemoveLastItem();
                            LoadNextImage(CurrentFolder);
                            break;
                        default:
                            ShowErrorMessage("Something smells rotten in Denmark");
                            break;
                    }

                    //fileActionRepository.Print();
                }
                else
                {
                    ShowWarningMessage("Action Queue Empty");
                }                
            }
            catch (Exception ex)
            {
                ShowErrorMessage(ex.Message);
            }
        }
        private void ButtonResetIgnored_Click(object sender, RoutedEventArgs e)
        {
            fileActionRepository.ResetSkippedFiles(CurrentFolder);
            LoadNextImage(CurrentFolder);
        }
        private void ListSimilar_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (suppressGroupSelection)
                return;
            // Highlighted tile = photo that Skip/Delete/Rotate/Open act on
            if (ListSimilar.SelectedItem is SimilarPhotoItem item)
            {
                CurrentFile = item.Path;
                lblBottomLeft.Content = item.FileName;
            }
        }
        private void MosaicTile_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is SimilarPhotoItem item)
            {
                EnlargeGroupPhoto(item);
                // Otherwise it bubbles to ImageArea, which would go straight back to the mosaic
                e.Handled = true;
            }
        }
        private void ImageArea_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (IsGroupActive && groupPhotoEnlarged)
            {
                ShowMosaic();
            }
        }
        private void ImageArea_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateMosaicColumns();
        }
        private void MosaicPanel_Loaded(object sender, RoutedEventArgs e)
        {
            mosaicPanel = sender as UniformGrid;
            UpdateMosaicColumns();
        }
        private void ToggleGroupSimilar_Changed(object sender, RoutedEventArgs e)
        {
            if (similarPhotoDetector == null)
                return;
            bool enabled = toggleGroupSimilar.IsChecked.GetValueOrDefault();
            similarPhotoDetector.Options.Enabled = enabled;

            if (string.IsNullOrEmpty(CurrentFolder))
                return;
            if (enabled)
            {
                // Regroup starting from the next pending photo
                LoadNextImage(CurrentFolder);
            }
            else
            {
                // Back to one photo at a time; keep the highlighted photo
                groupCancellation?.Cancel();
                ClearGroup();
                if (CurrentFile != null)
                {
                    _ = LoadImageAsync(CurrentFile, false);
                }
            }
        }
        private void ButtonGroupSelectAll_Click(object sender, RoutedEventArgs e)
        {
            foreach (SimilarPhotoItem item in groupItems)
                item.IsChecked = true;
        }
        private void ButtonGroupSelectNone_Click(object sender, RoutedEventArgs e)
        {
            foreach (SimilarPhotoItem item in groupItems)
                item.IsChecked = false;
        }

        #endregion

        #region FUNCTIONS

        private void AddFolderToCombobox(string pathToAdd)
        {
            if (folderItems.Where(i => string.Equals(i.Path, pathToAdd, StringComparison.OrdinalIgnoreCase)).Count() == 0)
            {
                if (folderItems.Count == 0)
                {
                    CbdFolder.Items.Clear();
                }

                FolderItem item = new FolderItem();
                item.TimestampAdded = DateTime.Now;
                item.Path = pathToAdd;
                item.Name = System.IO.Path.GetFileName(pathToAdd);
                folderItems.Insert(0, item);

                CbdFolder.Items.Insert(0, item);
                UpdateFolderDisplayNames();
                CbdFolder.SelectedIndex = 0;

                if(fileActionRepository.GetScannedFolders().Where(x => x.source == pathToAdd).Count() == 0)
                {
                    fileActionRepository.AddAction(ActionType.ScanFolder, pathToAdd, null);
                }
            }
            else
            {
                ShowErrorMessage("Folder already exists");
            }
        }
        private void UpdateFolderDisplayNames()
        {
            foreach (FolderItem item in folderItems)
            {
                bool duplicatedName = folderItems.Count(i => string.Equals(i.Name, item.Name, StringComparison.OrdinalIgnoreCase)) > 1;
                item.DisplayName = duplicatedName
                    ? Path.Combine(Path.GetFileName(Path.GetDirectoryName(item.Path)), item.Name)
                    : item.Name;
            }
            CbdFolder.Items.Refresh();
        }
        private void ScanFolder(string folder)
        {
            try
            {
                CurrentFolder = folder;
                SubFoldersButtonPanel.Children.Clear();

                //Folder Scanning
                string[] directories = Directory.GetDirectories(folder, "*", SearchOption.TopDirectoryOnly);
                foreach (string item in directories)
                {
                    Button btn = new Button()
                    {
                        Content = System.IO.Path.GetFileName(item),
                        HorizontalAlignment = HorizontalAlignment.Left,
                        Margin = new Thickness(0, 5, 0, 0),
                        Width = 110,
                        Height = 30
                    };
                    btn.Click += BtnMoveImageToFolder_Click;
                    SubFoldersButtonPanel.Children.Add(btn);
                }
                                
                LastFileHash = null;
                LastFilePath = null;
                LoadNextImage(folder);

                fileActionRepository.UpdateScannedFolder(folder);
            }
            catch (Exception ex)
            {
                ShowErrorMessage(ex.Message);
            }
        }
        // async void: callers don't wait for the photo to finish loading (the UI shows a loading state meanwhile)
        private async void LoadNextImage(string folder)
        {
            try
            {
                // Images
                string[] fileExtension = new string[] { ".jpg", ".png", ".jpeg", ".bmp", ".gif", ".jfif" };
                List<string> ImagesInDirectory = Directory.GetFiles(folder, "*.*", SearchOption.TopDirectoryOnly)
                    .Where(file => fileExtension.Contains(System.IO.Path.GetExtension(file).ToLower()))
                    .OrderBy(file => System.IO.Path.GetFileNameWithoutExtension(file))
                    .ToList();

                int numberOfFiles = ImagesInDirectory.Count();

                HashSet<string> skippedFiles = new HashSet<string>(fileActionRepository.GetSkippedItems(folder), StringComparer.OrdinalIgnoreCase);
                ImagesInDirectory.RemoveAll(x => skippedFiles.Contains(x));

                // Only skipped files that still exist in the folder count as processed
                int processedFiles = numberOfFiles - ImagesInDirectory.Count;

                if (ImagesInDirectory.Count == 0)
                {
                    CurrentFile = null;
                    imgMain.Source = null;
                    StartGroupDetection(ImagesInDirectory);
                    lblBottomLeft.Content = "No images left";
                    lblBottomRight.Content = String.Format("{0} of {1}", processedFiles, numberOfFiles);
                    ShowInfoMessage("No images left in folder");
                    return;
                }

                lblBottomRight.Content = String.Format("{0} of {1} {2}%", processedFiles + 1, numberOfFiles, Math.Floor((double)(processedFiles + 1) * 100 / numberOfFiles));

                string image = ImagesInDirectory.First();
                CurrentFile = image;
                lblBottomLeft.Content = string.Format("{0}", System.IO.Path.GetFileName(image));

                // In parallel with loading the photo
                StartGroupDetection(ImagesInDirectory);

                bool? loaded = await LoadImageAsync(image);
                if (loaded == false && CurrentFile == image)
                {
                    CurrentFile = null;
                    lblBottomLeft.Content = string.Format("Not Loaded {0}", System.IO.Path.GetFileName(image));
                }
            }
            catch (Exception ex)
            {
                ShowErrorMessage(ex.Message);
            }
        }

        /// <summary>
        /// Loads a photo into imgMain without blocking the UI (copy, hash and decode run in the background).
        /// Returns true if shown, false if it failed, null if a newer load replaced this one before it finished.
        /// </summary>
        private async Task<bool?> LoadImageAsync(string imgPath, bool checkDuplicated = true)
        {
            int version = ++imageLoadVersion;
            SetImageLoading(true, string.Format("Loading {0}…", Path.GetFileName(imgPath)));
            try
            {
                DecodedImage decoded = await Task.Run(() => DecodeImage(imgPath));
                if (version != imageLoadVersion)
                    return null;

                if (checkDuplicated)
                {
                    CheckDuplicatedFile(imgPath, decoded.Hash);
                    LastFileHash = decoded.Hash;
                    LastFilePath = imgPath;
                }
                imgMain.Source = decoded.Bitmap;
                return true;
            }
            catch (Exception ex)
            {
                if (version != imageLoadVersion)
                    return null;
                imgMain.Source = null;
                ShowErrorMessage(String.Format("Error openning file {0}: {1}", imgPath, ex.Message));
                return false;
            }
            finally
            {
                if (version == imageLoadVersion)
                    SetImageLoading(false);
            }
        }

        private class DecodedImage
        {
            public BitmapSource Bitmap;
            public string Hash;
        }

        // Runs on a background thread: no UI access here
        private static DecodedImage DecodeImage(string imgPath)
        {
            // Decode from a temp copy so the original isn't locked and can be moved/rotated
            string tempfileName = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + Path.GetExtension(imgPath));
            File.Copy(imgPath, tempfileName, true);

            string hash = (new FileHash()).GetHashSha256(tempfileName);
            Rotation rotation = ImageUtil.GetRotateFromExif(tempfileName);

            BitmapImage bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.UriSource = new Uri(tempfileName);
            bitmap.UriCachePolicy = new RequestCachePolicy(RequestCacheLevel.BypassCache);
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            bitmap.Rotation = rotation;
            bitmap.EndInit();
            bitmap.Freeze(); // required to hand it to the UI thread

            return new DecodedImage { Bitmap = bitmap, Hash = hash };
        }

        /// <summary>
        /// Busy state while a photo loads: clicks on the action buttons are blocked at once (no flicker), and the
        /// spinner overlay + greyed-out buttons only appear if it takes longer than a moment.
        /// </summary>
        private async void SetImageLoading(bool loading, string text = null)
        {
            isLoadingImage = loading;
            ActionsPanel.IsHitTestVisible = !loading;
            if (!loading)
            {
                LoadingOverlay.Visibility = Visibility.Collapsed;
                ActionsPanel.IsEnabled = true;
                return;
            }

            lblLoading.Text = text;
            int version = imageLoadVersion;
            await Task.Delay(200);
            if (isLoadingImage && version == imageLoadVersion)
            {
                LoadingOverlay.Visibility = Visibility.Visible;
                ActionsPanel.IsEnabled = false;
            }
        }

        private bool RotateImage(string path, RotateFlip rotation)
        {
            try
            {
                RotateImageFile(path, rotation);
                return true;
            }
            catch (Exception ex)
            {
                ShowErrorMessage(String.Format("Error rotating file {0}: {1}", path, ex.Message));
                return false;
            }
        }
        // No UI access: also called from a background thread
        private void RotateImageFile(string path, RotateFlip rotation)
        {
            Bitmap bitmap = (Bitmap)Bitmap.FromFile(path);
            bitmap.RotateFlip(rotation == RotateFlip.left ? RotateFlipType.Rotate90FlipXY : RotateFlipType.Rotate270FlipXY);
            SaveImage(bitmap, path);
        }
        private void SaveImage(Bitmap bitmap, string filename)
        {
            string fileExtension = System.IO.Path.GetExtension(filename).ToLower();

            switch (fileExtension)
            {
                case ".jpg":
                case ".jfif":
                case ".jpeg":
                    SaveImageJpeg(bitmap, filename);
                    break;
                case ".png":
                    bitmap.Save(filename);
                    break;
                case ".bmp":
                    break;
                case ".gif":
                    break;
                default:
                    break;
            }
        }
        private void SaveImageJpeg(Bitmap bitmap, string filename)
        {
            ImageCodecInfo myImageCodecInfo;
            System.Drawing.Imaging.Encoder myEncoder;
            EncoderParameter myEncoderParameter;
            EncoderParameters myEncoderParameters;

            myImageCodecInfo = GetEncoderInfo("image/jpeg");
            myEncoder = System.Drawing.Imaging.Encoder.Quality;

            myEncoderParameters = new EncoderParameters(1);
            myEncoderParameter = new EncoderParameter(myEncoder, 100L);
            myEncoderParameters.Param[0] = myEncoderParameter;
            bitmap.Save(filename, myImageCodecInfo, myEncoderParameters);
        }
        private void MoveImageToFolder(string selectedFolder, bool overwriteFileIfExists)
        {   
            string destination = Path.Combine(CurrentFolder, selectedFolder, System.IO.Path.GetFileName(CurrentFile));
            if (overwriteFileIfExists || File.Exists(destination) == false)
            {
                File.Move(CurrentFile, destination,true);
                fileActionRepository.AddAction(ActionType.Move, CurrentFile, destination);                
            }
            else
            {
                ShowInfoMessage("File already exists in destination folder");
            }
            LoadNextImage(CurrentFolder);
            logger.Debug(string.Format("Moving file {0} to {1}", CurrentFile, destination));
        }
        private void MoveGroupToFolder(string selectedFolder, bool overwriteFileIfExists)
        {
            List<string> selected = groupItems.Where(i => i.IsChecked).Select(i => i.Path).ToList();
            if (selected.Count == 0)
            {
                ShowWarningMessage("No photos selected in the group");
                return;
            }

            string batchId = Guid.NewGuid().ToString("N");
            int moved = 0;
            int alreadyExisting = 0;
            try
            {
                foreach (string source in selected)
                {
                    if (!File.Exists(source))
                        continue;
                    string destination = Path.Combine(CurrentFolder, selectedFolder, Path.GetFileName(source));
                    if (overwriteFileIfExists || File.Exists(destination) == false)
                    {
                        File.Move(source, destination, true);
                        // Recorded per file so a failure halfway leaves the already moved ones undoable
                        fileActionRepository.AddAction(ActionType.Move, source, destination, batchId);
                        moved++;
                        logger.Debug(string.Format("Moving file {0} to {1}", source, destination));
                    }
                    else
                    {
                        alreadyExisting++;
                    }
                }
            }
            finally
            {
                LoadNextImage(CurrentFolder);
            }

            if (alreadyExisting > 0)
            {
                ShowInfoMessage(string.Format("{0} file(s) already exist in destination folder and were not moved", alreadyExisting));
            }
            else if (moved > 1)
            {
                ShowMoveMessage(string.Format("{0} photos moved to {1}", moved, selectedFolder));
            }
        }

        /// <summary>
        /// Looks in the background for photos similar to pending[0] that follow it, and shows them as a group.
        /// </summary>
        private async void StartGroupDetection(List<string> pending)
        {
            groupCancellation?.Cancel();
            CancellationTokenSource cancellation = new CancellationTokenSource();
            groupCancellation = cancellation;
            ClearGroup();

            if (!similarPhotoDetector.Options.Enabled || pending == null || pending.Count < 2)
                return;

            List<string> window = pending.Take(similarPhotoDetector.Options.MaxGroupSize + 1).ToList();
            similarPhotoDetector.Trim(window);

            SetGroupSearching(true, cancellation);
            Progress<int> progress = new Progress<int>(analyzed =>
            {
                if (groupCancellation == cancellation)
                    lblGroupSearch.Text = string.Format("Looking for similar photos… {0} analyzed", analyzed);
            });

            try
            {
                SimilarGroup group = await Task.Run(() => similarPhotoDetector.FindGroup(window, cancellation.Token, progress), cancellation.Token);
                if (cancellation.IsCancellationRequested || groupCancellation != cancellation || group.Photos.Count < 2)
                    return;
                ShowGroup(group);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                logger.Error(ex, "Error detecting similar photos");
            }
            finally
            {
                if (groupCancellation == cancellation)
                    SetGroupSearching(false, cancellation);
            }
        }
        /// <summary>
        /// While searching, moving is blocked (it would move just one photo of a group still being found); the
        /// progress bar only appears if the search takes more than a moment.
        /// </summary>
        private async void SetGroupSearching(bool searching, CancellationTokenSource cancellation)
        {
            isSearchingGroup = searching;
            SubFoldersButtonPanel.IsHitTestVisible = !searching;
            if (!searching)
            {
                GroupSearchPanel.Visibility = Visibility.Collapsed;
                SubFoldersButtonPanel.IsEnabled = true;
                return;
            }

            lblGroupSearch.Text = "Looking for similar photos…";
            await Task.Delay(300);
            if (isSearchingGroup && groupCancellation == cancellation)
            {
                GroupSearchPanel.Visibility = Visibility.Visible;
                SubFoldersButtonPanel.IsEnabled = false;
            }
        }
        private void ShowGroup(SimilarGroup similarGroup)
        {
            List<PhotoInfo> group = similarGroup.Photos;
            groupTruncated = similarGroup.Truncated;
            suppressGroupSelection = true;
            try
            {
                groupItems.Clear();
                foreach (PhotoInfo info in group)
                {
                    SimilarPhotoItem item = new SimilarPhotoItem
                    {
                        Path = info.Path,
                        FileName = Path.GetFileName(info.Path),
                        Thumbnail = info.Thumbnail,
                        IsChecked = true
                    };
                    item.PropertyChanged += GroupItem_PropertyChanged;
                    groupItems.Add(item);
                }
                ListSimilar.SelectedItem = groupItems.FirstOrDefault(i => string.Equals(i.Path, CurrentFile, StringComparison.OrdinalIgnoreCase));
                GroupPanel.Visibility = Visibility.Visible;
                UpdateGroupLabel();
                ShowMosaic();
            }
            finally
            {
                suppressGroupSelection = false;
            }
        }
        private void ShowMosaic()
        {
            groupPhotoEnlarged = false;
            imgMain.Visibility = Visibility.Collapsed;
            ListSimilar.Visibility = Visibility.Visible;
            UpdateMosaicColumns();
        }
        private async void EnlargeGroupPhoto(SimilarPhotoItem item)
        {
            suppressGroupSelection = true;
            ListSimilar.SelectedItem = item;
            suppressGroupSelection = false;

            CurrentFile = item.Path;
            lblBottomLeft.Content = item.FileName;
            groupPhotoEnlarged = true;
            // Show the mosaic thumbnail right away while the full-size photo loads
            imgMain.Source = item.Thumbnail;
            ListSimilar.Visibility = Visibility.Collapsed;
            imgMain.Visibility = Visibility.Visible;

            bool? loaded = await LoadImageAsync(item.Path, false);
            if (loaded == false && groupPhotoEnlarged)
            {
                ShowMosaic();
            }
        }
        /// <summary>Picks the number of mosaic columns that makes the photos as large as possible in the available area.</summary>
        private void UpdateMosaicColumns()
        {
            if (mosaicPanel == null || groupItems.Count == 0)
                return;

            double width = ImageArea.ActualWidth - 20;   // ListBox margin + borders
            double height = ImageArea.ActualHeight - 10;
            if (width <= 0 || height <= 0)
                return;

            // Typical photo aspect ratio in the group (portrait < 1 < landscape)
            double aspect = groupItems
                .Select(i => i.Thumbnail as BitmapSource)
                .Where(b => b != null && b.PixelHeight > 0)
                .Select(b => (double)b.PixelWidth / b.PixelHeight)
                .DefaultIfEmpty(4.0 / 3.0)
                .Average();

            const double tileExtra = 26; // padding + file name row
            int count = groupItems.Count;
            int bestColumns = 1;
            double bestArea = 0;
            for (int columns = 1; columns <= count; columns++)
            {
                int rows = (int)Math.Ceiling((double)count / columns);
                double tileWidth = width / columns - 6;
                double tileHeight = height / rows - tileExtra;
                if (tileWidth <= 0 || tileHeight <= 0)
                    continue;
                double photoWidth = Math.Min(tileWidth, tileHeight * aspect);
                double area = photoWidth * (photoWidth / aspect);
                if (area > bestArea)
                {
                    bestArea = area;
                    bestColumns = columns;
                }
            }
            mosaicPanel.Columns = bestColumns;
            mosaicPanel.Rows = (int)Math.Ceiling((double)count / bestColumns);
        }
        private void ClearGroup()
        {
            suppressGroupSelection = true;
            try
            {
                foreach (SimilarPhotoItem item in groupItems)
                    item.PropertyChanged -= GroupItem_PropertyChanged;
                groupItems.Clear();
                GroupPanel.Visibility = Visibility.Collapsed;
                ListSimilar.Visibility = Visibility.Collapsed;
                imgMain.Visibility = Visibility.Visible;
                groupPhotoEnlarged = false;
                groupTruncated = false;
                // A cancelled search doesn't reset its own state (its finally sees a newer search or none)
                SetGroupSearching(false, null);
            }
            finally
            {
                suppressGroupSelection = false;
            }
        }
        private void GroupItem_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(SimilarPhotoItem.IsChecked))
                UpdateGroupLabel();
        }
        private void UpdateGroupLabel()
        {
            if (groupTruncated)
            {
                // Long bursts: the group hit MaxGroupSize and more similar photos follow
                lblGroup.Text = string.Format("Similar photos: {0}+ ({1} selected) — more similar photos follow after these", groupItems.Count, groupItems.Count(i => i.IsChecked));
            }
            else
            {
                lblGroup.Text = string.Format("Similar photos: {0} ({1} selected)", groupItems.Count, groupItems.Count(i => i.IsChecked));
            }
        }
        private async void RefreshGroupThumbnail(string path)
        {
            SimilarPhotoItem item = groupItems.FirstOrDefault(i => string.Equals(i.Path, path, StringComparison.OrdinalIgnoreCase));
            if (item == null)
                return;
            try
            {
                PhotoInfo info = await Task.Run(() => similarPhotoDetector.GetInfo(path));
                if (info != null)
                    item.Thumbnail = info.Thumbnail;
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "Error refreshing thumbnail");
            }
        }

        private void SkipFile(string file)
        {
            fileActionRepository.AddAction(ActionType.Skip, CurrentFile, null);
        }
        private void CheckDuplicatedFile(string file, string hash)
        {
            // Reloading the same photo (e.g. after toggling grouping) is not a duplicate
            bool samePhoto = string.Equals(file, LastFilePath, StringComparison.OrdinalIgnoreCase);
            if(LastFileHash != null && hash == LastFileHash && !samePhoto)
            {
                ShowInfoMessage(string.Format("Duplicated file {0}, same hash as last loaded image", Path.GetFileNameWithoutExtension(file)), null, 15);
            } 
        }

        private static ImageCodecInfo GetEncoderInfo(String mimeType)
        {
            int j;
            ImageCodecInfo[] encoders;
            encoders = ImageCodecInfo.GetImageEncoders();
            for (j = 0; j < encoders.Length; ++j)
            {
                if (encoders[j].MimeType == mimeType)
                    return encoders[j];
            }
            return null;
        }

        #endregion

        #region ERRORS
        private void ShowErrorMessage(string message, Action method = null)
        {
            ShowMessage("Error", message, System.Windows.Media.Colors.Red, System.Windows.Media.Colors.White, 5, method);
        }
        private void ShowWarningMessage(string message, Action method = null)
        {
            ShowMessage("Warning", message, System.Windows.Media.Colors.Orange, System.Windows.Media.Colors.Black, 5, method);
        }
        private void ShowInfoMessage(string message, Action method = null, int seconds = 5)
        {
            ShowMessage("Info", message, System.Windows.Media.Colors.ForestGreen, System.Windows.Media.Colors.White, seconds, method);
        }
        // Blue, so group moves aren't confused with the green info/duplicate messages
        private void ShowMoveMessage(string message, int seconds = 3)
        {
            ShowMessage("Moved", message, System.Windows.Media.Colors.RoyalBlue, System.Windows.Media.Colors.White, seconds, null);
        }
        private void ShowMessage(string title, string message, System.Windows.Media.Color foreground, System.Windows.Media.Color background, int seconds, Action method)
        {
            NotificationContent content = new NotificationContent
            {
                Title = title,
                Message = message,
                Type = NotificationType.Warning,                
                RowsCount = 3, //Will show 3 rows and trim after
                LeftButtonAction = method, 
                //RightButtonAction = () => SomeAction(), //Action on right button click,  button will not show if it null                
                CloseOnClick = true, // Set true if u want close message when left mouse button click on message (base = true)
                Background = new System.Windows.Media.SolidColorBrush(foreground),
                Foreground = new System.Windows.Media.SolidColorBrush(background)
            };
            notificationManager.Show(content, null, new TimeSpan(0,0,seconds));
        }
        #endregion
    }
}
