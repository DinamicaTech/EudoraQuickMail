using System.Windows;
using QuickMail.Services;

namespace QuickMail.Views;

public partial class ProofreadingProviderWindow : Window
{
    public ProofreadingProviderKind Provider => LocalOption.IsChecked == true
        ? ProofreadingProviderKind.Local : ProofreadingProviderKind.Online;

    public ProofreadingProviderWindow(ProofreadingProviderKind selected)
    {
        InitializeComponent();
        LocalOption.IsChecked = selected == ProofreadingProviderKind.Local;
        OnlineOption.IsChecked = selected != ProofreadingProviderKind.Local;
    }

    private void Save_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
