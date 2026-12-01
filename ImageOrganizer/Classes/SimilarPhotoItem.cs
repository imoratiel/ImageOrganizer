using System.ComponentModel;
using System.Windows.Media;

namespace ImageOrganizer.Classes
{
    // Public: WPF bindings don't resolve properties of internal types
    public class SimilarPhotoItem : INotifyPropertyChanged
    {
        private bool isChecked = true;
        private ImageSource thumbnail;

        public string Path { get; set; }
        public string FileName { get; set; }

        public bool IsChecked
        {
            get { return isChecked; }
            set
            {
                if (isChecked == value) return;
                isChecked = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked)));
            }
        }

        public ImageSource Thumbnail
        {
            get { return thumbnail; }
            set
            {
                thumbnail = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;
    }
}
