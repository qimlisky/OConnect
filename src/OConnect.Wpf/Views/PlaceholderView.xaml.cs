using System.Windows.Controls;

namespace OConnect.Wpf.Views;

public partial class PlaceholderView : UserControl
{
    public PlaceholderView(string title, string subtitle, IEnumerable<string> bullets)
    {
        InitializeComponent();

        TitleText.Text = title;
        SubtitleText.Text = subtitle;
        BulletList.ItemsSource = bullets;
    }
}
