using System.Windows.Controls;

namespace NirZonshine.NINA.HorizonStudio.Views {
    /// <summary>
    /// Interaction logic for HorizonManagementCard.xaml
    /// </summary>
    public partial class HorizonManagementCard : UserControl {
        public HorizonManagementCard() {
            InitializeComponent();
        }

        private void SaveButton_Click(object sender, System.Windows.RoutedEventArgs e) {
            var btn = (Button)sender;
            if (btn.ContextMenu != null) {
                btn.ContextMenu.PlacementTarget = btn;
                btn.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
                btn.ContextMenu.IsOpen = true;
            }
        }
    }
}
