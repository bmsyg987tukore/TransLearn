using System.Windows;
using System.Windows.Controls;

namespace TransLearn.Views;

public partial class LearningView : Page
{
    public LearningView() => InitializeComponent();

    private void Tab_WordList(object sender, RoutedEventArgs e)
    {
        WordListPanel.Visibility = Visibility.Visible;
        QuizPanel.Visibility     = Visibility.Collapsed;
    }

    private void Tab_Quiz(object sender, RoutedEventArgs e)
    {
        WordListPanel.Visibility = Visibility.Collapsed;
        QuizPanel.Visibility     = Visibility.Visible;
    }
}
