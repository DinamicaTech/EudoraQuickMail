using System.Windows;
using System.Windows.Controls;

namespace QuickMail.Views;

public partial class ProofreadingLanguageWindow : Window
{
    public string SelectedLanguage => (LanguageBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "es-ES";

    public ProofreadingLanguageWindow() => InitializeComponent();

    private void Continue_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
