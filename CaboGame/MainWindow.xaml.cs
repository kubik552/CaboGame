using System.Windows;

namespace CaboGame
{
    public partial class MainWindow : Window
    {
        public MainWindow()
        {
            InitializeComponent();
        }

        private void Network_Click(object sender, RoutedEventArgs e)
        {
            new LobbyWindow().ShowDialog();
        }

        private void Rules_Click(object sender, RoutedEventArgs e)
        {
            new RulesWindow().ShowDialog();
        }

        private void Exit_Click(object sender, RoutedEventArgs e)
        {
            Application.Current.Shutdown();
        }
    }
}
