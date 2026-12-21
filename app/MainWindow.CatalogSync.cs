using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace MeuGestorVODs;

public partial class MainWindow
{
    private CatalogSyncRun? _catalogPending;
    private CatalogConnection? _catalogConnection;
    private bool _catalogSending;
    private CancellationTokenSource? _catalogCts;

    private bool CanCloseCatalogSync()
    {
        if (_catalogSending) {
            System.Windows.MessageBox.Show("Cancele o envio e aguarde a confirmação da pausa antes de fechar.",
                "CentralHub", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }
        if (_catalogPending == null) return true;
        var r = _catalogPending;
        return System.Windows.MessageBox.Show(
            $"Há uma sincronização incompleta: {r.Confirmed} de {r.Plan.Total} confirmados.\n" +
            "Ao fechar, o lote pendente em memória será descartado. Os registros já recebidos na VM não serão apagados.\n" +
            "Um lote sem resposta pode ter sido recebido. Deseja fechar?",
            "CentralHub", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
    }

    private void ShowCatalogProgress(CatalogSyncRun run, string prefix)
    {
        CatalogSendProgress.Visibility = Visibility.Visible;
        CatalogSendInfo.Visibility = Visibility.Visible;
        CatalogSendProgress.Maximum = Math.Max(1, run.Plan.Total);
        CatalogSendProgress.Value = run.Confirmed;
        CatalogSendInfo.Text = $"{prefix} | Confirmados: {run.Confirmed}/{run.Plan.Total} | " +
            $"Lotes: {run.NextIndex}/{run.Plan.Batches.Count} | Novos: {run.Inserted} | Atualizados: {run.Updated}";
        StatusMessage = CatalogSendInfo.Text;
    }

    private async void SendCentralHubCatalog_Click(object sender, RoutedEventArgs e)
    {
        if (_catalogSending) {
            _catalogCts?.Cancel();
            CatalogSendInfo.Text = "Cancelamento solicitado. Aguardando o lote em trânsito...";
            return;
        }
        if (IsLoading || IsAnalyzingLinks || _isDownloadRunning) {
            System.Windows.MessageBox.Show("Aguarde as operações em andamento terminarem.", "CentralHub",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var button = sender as System.Windows.Controls.Button;
        try
        {
            if (_catalogPending != null)
            {
                var previous = _catalogPending;
                var retry = System.Windows.MessageBox.Show(
                    $"{previous.Confirmed} de {previous.Plan.Total} item(ns) confirmados.\n\n" +
                    "Sim: continuar os lotes pendentes com as mesmas identificações.\n" +
                    "Não: descartar o plano pendente e preparar os itens marcados agora. " +
                    "Registros já recebidos permanecerão na VM.\nCancelar: voltar.",
                    "CentralHub — sincronização pendente", MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Warning, MessageBoxResult.Cancel);
                if (retry == MessageBoxResult.Cancel) return;
                if (retry == MessageBoxResult.No) { _catalogPending = null; _catalogConnection = null; }
            }
            if (_catalogPending == null)
            {
                if (!EntriesList.CommitEdit(DataGridEditingUnit.Cell, true) ||
                    !EntriesList.CommitEdit(DataGridEditingUnit.Row, true))
                {
                    System.Windows.MessageBox.Show("Conclua a edição da seleção primeiro.", "CentralHub",
                        MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
                // Snapshot is captured on the UI thread before processing in the background.
                var marked = FilteredEntries.Where(x => x.IsSelected)
                    .Select(CatalogSyncItem.FromEntry).ToList();
                int unclassifiedOnline = marked.Count(x => x.reported_status == "ONLINE" && x.kind == "UNKNOWN");
                int offline = marked.Count(x => x.reported_status == "OFFLINE");
                int uncheckedItems = marked.Count(x => x.reported_status == "NOT_CHECKED");
                _catalogSending = true;
                if (button != null) button.IsEnabled = false;
                StatusMessage = "CentralHub: preparando lotes em memória...";
                CatalogSyncPlan plan;
                try { plan = await Task.Run(() => CatalogSyncProtocol.PrepareMany(marked)); }
                finally {
                    _catalogSending = false;
                    if (button != null) button.IsEnabled = true;
                }
                if (plan.Total == 0)
                {
                    StatusMessage = "CentralHub: nenhum item elegível.";
                    string hint = unclassifiedOnline > 0
                        ? "\n\nUse Classificar Selecionados para confirmar LIVE ou VOD nos links ONLINE sem classificação."
                        : "";
                    System.Windows.MessageBox.Show(
                        $"Marcados: {plan.Marked}. Excluídos: {plan.Excluded}. Inválidos: {plan.Invalid}.\n" +
                        $"ONLINE sem classificação: {unclassifiedOnline} | OFFLINE: {offline} | Não testados: {uncheckedItems}.\n" +
                        "Nenhum item elegível." + hint,
                        "CentralHub", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                var connection = CatalogConnectionSettings.Load();
                if (connection == null)
                {
                    StatusMessage = "CentralHub: configure a conexão antes de enviar.";
                    System.Windows.MessageBox.Show("Configure a conexão em Menu > CentralHub antes de enviar.", "CentralHub",
                        MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                var consent = System.Windows.MessageBox.Show(
                    $"Enviar {plan.Total} link(s) ONLINE e classificados para {connection.Origin.GetLeftPart(UriPartial.Authority)} em {plan.Batches.Count} lote(s)?\n\n" +
                    $"LIVE: {plan.Live}   VOD: {plan.Vod}\n" +
                    $"Excluídos: {plan.Excluded} (ONLINE sem classificação: {unclassifiedOnline}; OFFLINE: {offline}; não testados: {uncheckedItems})\n" +
                    $"URLs ou metadados inválidos: {plan.Invalid}\nDuplicados exatos omitidos: {plan.Duplicates}\n\n" +
                    "Envie apenas fontes autorizadas. A VM armazenará as URLs originais criptografadas. " +
                    "O resultado do checker é informado pelo Windows; a qualificação audiovisual da VM é separada.",
                    "CentralHub — confirmar importação", MessageBoxButton.YesNo,
                    MessageBoxImage.Question, MessageBoxResult.No);
                if (consent != MessageBoxResult.Yes) return;
                _catalogConnection = connection;
                _catalogPending = new CatalogSyncRun(plan);
            }

            var run = _catalogPending!;
            _catalogSending = true;
            _catalogCts = new CancellationTokenSource();
            if (button != null) { button.Content = "Cancelar envio"; button.IsEnabled = true; }
            while (!run.Complete)
            {
                _catalogCts.Token.ThrowIfCancellationRequested();
                ShowCatalogProgress(run, $"Enviando lote {run.NextIndex + 1}");
                var batch = run.Current;
                var receipt = await CatalogSyncClient.SendAsync(_catalogConnection!, batch, _catalogCts.Token);
                run.Acknowledge(batch, receipt.Inserted, receipt.Updated, receipt.Replayed);
                ShowCatalogProgress(run, "Lote confirmado");
            }
            _catalogPending = null;
            _catalogConnection = null;
            ShowCatalogProgress(run, "Sincronização concluída");
            System.Windows.MessageBox.Show(
                $"Sincronização confirmada pela CentralHub.\nLotes: {run.NextIndex}\nNovos: {run.Inserted}\n" +
                $"Atualizados: {run.Updated}\nLotes recuperados por reenvio: {run.Replayed}",
                "CentralHub — envio concluído", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (OperationCanceledException)
        {
            if (_catalogPending != null) ShowCatalogProgress(_catalogPending, "Pausado; clique para continuar");
            System.Windows.MessageBox.Show("Envio cancelado. Lotes confirmados permanecem na VM; o lote em trânsito será repetido com a mesma identificação.",
                "CentralHub", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (InvalidOperationException ex) when (!_catalogSending && _catalogPending == null)
        {
            System.Windows.MessageBox.Show(ex.Message, "CentralHub", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (CatalogSyncException ex)
        {
            if (_catalogPending != null) ShowCatalogProgress(_catalogPending, "Lote pendente de confirmação");
            System.Windows.MessageBox.Show(ex.Message + "\nClique em Enviar para continuar os lotes pendentes.",
                "CentralHub", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception)
        {
            if (_catalogPending != null) ShowCatalogProgress(_catalogPending, "Sincronização não confirmada");
            System.Windows.MessageBox.Show("Operação não confirmada. Nenhuma URL foi exibida.",
                "CentralHub", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _catalogCts?.Dispose();
            _catalogCts = null;
            _catalogSending = false;
            if (button != null) { button.Content = "Enviar para CentralHub"; button.IsEnabled = true; }
        }
    }
}