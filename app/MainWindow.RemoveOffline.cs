using System;
using System.Linq;
using System.Windows;

namespace MeuGestorVODs;

public partial class MainWindow
{
    private void RemoveCheckedOffline_Click(object sender, RoutedEventArgs e)
    {
        if (IsLoading || IsAnalyzingLinks || _isDownloadRunning || _catalogSending || _catalogPending != null)
        {
            System.Windows.MessageBox.Show(
                "Aguarde a operação em andamento ou resolva o lote pendente da CentralHub.",
                "Remover offline", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var removed = _allEntries.Where(x => OfflineRemovalPolicy.ShouldRemove(
            x.LastCheckedAt, x.CheckStatus == ItemStatus.Error)).ToHashSet();

        if (removed.Count == 0)
        {
            System.Windows.MessageBox.Show("Nenhum link efetivamente testado e marcado como OFFLINE encontrado.",
                "Remover offline", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        int remaining = _allEntries.Count - removed.Count;
        int untested = _allEntries.Count(x => !removed.Contains(x) &&
            (!x.LastCheckedAt.HasValue || (x.CheckStatus != ItemStatus.Ok && x.CheckStatus != ItemStatus.Error)));
        var confirm = System.Windows.MessageBox.Show(
            $"Remover {removed.Count} links testados OFFLINE de toda a lista carregada, inclusive grupos ocultos?\n\n" +
            $"Itens que permanecerão: {remaining}\nPendentes e não testados preservados: {untested}\n\n" +
            "O banco local, o histórico, a lista de origem e a CentralHub não serão apagados.",
            "Remover offline", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes) return;

        _allEntries.RemoveAll(x => removed.Contains(x));
        // Synchronize the backing collection in one refresh rather than thousands of individual removals.
        Entries.Clear();
        foreach (var item in _allEntries) Entries.Add(item);

        _selectedCategoryFilter = null;
        _selectedGroupKeyFilter = null;
        GroupFilterInfoText = string.Empty;
        FilterText = string.Empty;
        SelectedAnalysisFilter = "Todos";
        EntriesList.SelectedItem = null;
        BuildGroupIndex(_allEntries);
        ApplyFilter();
        EntriesList.Items.Refresh();

        int online = _allEntries.Count(x => x.LastCheckedAt.HasValue && x.CheckStatus == ItemStatus.Ok);
        int offline = _allEntries.Count(x => OfflineRemovalPolicy.ShouldRemove(x.LastCheckedAt, x.CheckStatus == ItemStatus.Error));
        int checkedCount = online + offline;
        int pending = _allEntries.Count - checkedCount;
        AnalysisProgressValue = _allEntries.Count == 0 ? 0 : checkedCount * 100.0 / _allEntries.Count;
        AnalysisProgressText = $"Lista atual: {_allEntries.Count} itens";
        AnalysisSummaryText = $"ONLINE: {online} | OFFLINE: {offline} | Pendentes/não testados: {pending}";
        StatusMessage = $"{removed.Count} offline removidos da lista atual. Restam {_allEntries.Count} itens.";
    }
}