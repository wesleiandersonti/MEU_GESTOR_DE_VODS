using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Wpf = System.Windows.Controls;

namespace MeuGestorVODs;

public partial class MainWindow
{
    private void MainMenuCentralHub_Click(object sender, RoutedEventArgs e)
    {
        if (_catalogSending || _catalogPending != null)
        {
            System.Windows.MessageBox.Show("Conclua ou descarte a sincronização pendente antes de alterar a conexão.", "CentralHub");
            return;
        }

        var dialog = new Window
        {
            Owner = this, Title = "CentralHub — conexão", Width = 510,
            SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var panel = new Wpf.StackPanel { Margin = new Thickness(20) };
        var address = new Wpf.TextBox { Margin = new Thickness(0, 5, 0, 12) };
        var password = new Wpf.PasswordBox { Margin = new Thickness(0, 5, 0, 12), MaxLength = 64 };
        var status = new Wpf.TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
        var save = new Wpf.Button { Content = "Verificar e salvar", Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 0, 5) };
        var import = new Wpf.Button { Content = "Importar conexão já homologada", Padding = new Thickness(10, 5, 10, 5) };
        CatalogConnection? saved = null;
        try
        {
            saved = CatalogConnectionSettings.Load();
            if (saved != null)
                address.Text = saved.Origin.GetLeftPart(UriPartial.Authority);
        }
        catch (CatalogSyncException ex) { status.Text = ex.Message; }
        panel.Children.Add(new Wpf.TextBlock { Text = "Endereço HTTPS da CentralHub (com porta, se necessário)" });
        panel.Children.Add(address);
        panel.Children.Add(new Wpf.TextBlock { Text = "Credencial de catálogo (deixe em branco para manter a atual)", TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(password);
        panel.Children.Add(save);
        panel.Children.Add(import);
        panel.Children.Add(status);
        dialog.Content = panel;

        bool busy = false;
        dialog.Closing += (_, args) => { if (busy) args.Cancel = true; };
        async Task VerifyAndSaveAsync(CatalogConnection connection)
        {
            if (System.Windows.MessageBox.Show(
                $"Validar e salvar a conexão HTTPS com {connection.Origin.GetLeftPart(UriPartial.Authority)}?\nA credencial será enviada somente a esse endereço.",
                "CentralHub", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            busy = true;
            address.IsEnabled = password.IsEnabled = save.IsEnabled = import.IsEnabled = false;
            status.Text = "Verificando HTTPS e catálogo...";
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var total = await CatalogSyncClient.TestAsync(connection, timeout.Token);
                CatalogConnectionSettings.Save(connection);
                saved = connection;
                address.Text = connection.Origin.GetLeftPart(UriPartial.Authority);
                password.Clear();
                status.Text = $"Conectado e salvo. {total:N0} registros no catálogo.";
            }
            catch (CatalogSyncException ex) { status.Text = ex.Message; }
            finally
            {
                busy = false;
                address.IsEnabled = password.IsEnabled = save.IsEnabled = import.IsEnabled = true;
            }
        }
        save.Click += async (_, _) =>
        {
            try
            {
                if (password.Password.Length == 0 && saved != null)
                {
                    var origin = new CatalogConnection(address.Text, saved.Token);
                    if (!origin.Origin.Equals(saved.Origin))
                        throw new CatalogSyncException("Para mudar o servidor, informe uma nova credencial.");
                    await VerifyAndSaveAsync(saved);
                }
                else await VerifyAndSaveAsync(new CatalogConnection(address.Text, password.Password));
            }
            catch (CatalogSyncException ex) { status.Text = ex.Message; }
        };
        import.Click += async (_, _) =>
        {
            try
            {
                var legacy = CatalogConnectionSettings.LoadLegacy();
                if (legacy == null) { status.Text = "Conexão anterior não encontrada."; return; }
                await VerifyAndSaveAsync(legacy);
            }
            catch (CatalogSyncException ex) { status.Text = ex.Message; }
        };
        dialog.ShowDialog();
    }
}
