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
        private void ButtonRotate_Click(object sender, RoutedEventArgs e)
        {
            if (CurrentFile != null)
            {
                System.Windows.Controls.Button obj = sender as System.Windows.Controls.Button;
                if (obj.Name == "btnRotateLeft")
                {
                    RotateImage(CurrentFile, RotateFlip.left);
                }
                else
                {
                    RotateImage(CurrentFile, RotateFlip.right);
                }
                LoadImage(CurrentFile, false);
                RefreshGroupThumbnail(CurrentFile);
            }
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
                                ShowInfoMessage(string.Format("{0} files moved back", moves.Count));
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
            if (ListSimilar.SelectedItem is SimilarPhotoItem item && !string.Equals(item.Path, CurrentFile, StringComparison.OrdinalIgnoreCase))
            {
                if (LoadImage(item.Path, false))
                {
                    CurrentFile = item.Path;
                    lblBottomLeft.Content = item.FileName;
                }
            }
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
                // Back to one photo at a time; keep the photo currently shown
                groupCancellation?.Cancel();
                ClearGroup();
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
        private void LoadNextImage(string folder)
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
                if (LoadImage(image))
                {
                    CurrentFile = image;
                    lblBottomLeft.Content = string.Format("{0}", System.IO.Path.GetFileName(image));
                }
                else
                {
                    CurrentFile = null;
                    lblBottomLeft.Content = string.Format("Not Loaded {0}", System.IO.Path.GetFileName(image));
                }

                StartGroupDetection(ImagesInDirectory);
            }
            catch (Exception ex)
            {
                ShowErrorMessage(ex.Message);
            }
        }

        /// <summary>
        /// Returns true if image is loaded
        /// </summary>
        /// <param name="imgPath"></param>
        /// <returns></returns>
        private bool LoadImage(string imgPath, bool checkDuplicated = true)
        {
            try
            {
                imgMain.Source = null;

                if (checkDuplicated)
                {
                    CheckDuplicatedFile(imgPath);
                }

                string tempfileName = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + Path.GetExtension(imgPath));
                File.Copy(imgPath, tempfileName, true);

                if (checkDuplicated)
                {
                    LastFileHash = (new FileHash()).GetHashSha256(tempfileName);
                    LastFilePath = imgPath;
                }

                Rotation rotation = ImageUtil.GetRotateFromExif(tempfileName);

                BitmapImage bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.UriSource = new Uri(tempfileName);
                bitmap.CacheOption = BitmapCacheOption.None;
                bitmap.UriCachePolicy = new RequestCachePolicy(RequestCacheLevel.BypassCache);
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.CreateOptions = BitmapCreateOptions.IgnoreImageCache;

                bitmap.Rotation = rotation;

                bitmap.EndInit();

                imgMain.Source = bitmap;

                return true;
            }
            catch (Exception ex)
            {
                ShowErrorMessage(String.Format("Error openning file {0}: {1}", imgPath, ex.Message));
                return false;
            }
        }

        private bool RotateImage(string path, RotateFlip rotation)
        {
            try
            {
                Bitmap bitmap = (Bitmap)Bitmap.FromFile(path);
                bitmap.RotateFlip(rotation == RotateFlip.left ? RotateFlipType.Rotate90FlipXY : RotateFlipType.Rotate270FlipXY);
                SaveImage(bitmap, path);
                return true;
            }
            catch (Exception ex)
            {
                ShowErrorMessage(String.Format("Error rotating file {0}: {1}", path, ex.Message));
                return false;
            }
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
                ShowInfoMessage(string.Format("{0} photos moved to {1}", moved, selectedFolder), null, 3);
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

            try
            {
                List<PhotoInfo> group = await Task.Run(() => similarPhotoDetector.FindGroup(window, cancellation.Token), cancellation.Token);
                if (cancellation.IsCancellationRequested || groupCancellation != cancellation || group.Count < 2)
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
        }
        private void ShowGroup(List<PhotoInfo> group)
        {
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
                ListSimilar.ScrollIntoView(ListSimilar.SelectedItem ?? groupItems[0]);
                GroupPanel.Visibility = Visibility.Visible;
                UpdateGroupLabel();
            }
            finally
            {
                suppressGroupSelection = false;
            }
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
            lblGroup.Text = string.Format("Similar photos: {0} ({1} selected)", groupItems.Count, groupItems.Count(i => i.IsChecked));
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
        private void CheckDuplicatedFile(string file)
        {
            string hash = (new FileHash()).GetHashSha256(file);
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
