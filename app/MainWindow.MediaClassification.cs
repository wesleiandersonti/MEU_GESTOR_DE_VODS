using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace MeuGestorVODs;

public partial class MainWindow
{
    private void ClassifySelected_Click(object sender, RoutedEventArgs e)
    {
        if (IsLoading || IsAnalyzingLinks || _isDownloadRunning || _catalogSending || _catalogPending != null)
        {
            System.Windows.MessageBox.Show(
                "Conclua as operações em andamento. Se houver envio pendente, use Enviar para CentralHub para retomá-lo ou descartar o plano antigo.",
                "Classificar Selecionados", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!EntriesList.CommitEdit(DataGridEditingUnit.Cell, true) ||
            !EntriesList.CommitEdit(DataGridEditingUnit.Row, true))
        {
            System.Windows.MessageBox.Show("Conclua a edição da seleção primeiro.", "Classificar Selecionados");
            return;
        }

        var selected = FilteredEntries.Where(x => x.IsSelected).Distinct().ToArray();
        if (selected.Length == 0)
        {
            System.Windows.MessageBox.Show("Marque os links que deseja classificar na lista atual.", "Classificar Selecionados");
            return;
        }

        const string live = "LIVE — Canal ao vivo";
        const string vod = "VOD — Vídeo sob demanda";
        const string unknown = "Não classificado";
        const string automatic = "Restaurar classificação automática";

        // No default choice: the user must explicitly confirm the intended media kind.
        var choice = PromptForChoice(
            $"Classificar {selected.Length:N0} item(ns) marcados e visíveis?\n" +
            "Escolha o tipo somente se souber o que o link representa.\n" +
            "A classificação vale para esta lista carregada. O status do checker\n" +
            "não muda; somente itens testados ONLINE e LIVE/VOD podem ser enviados.",
            "Classificar Selecionados", new[] { live, vod, unknown, automatic }, "");

        M3UMediaKind? kind;
        switch (choice)
        {
            case live: kind = M3UMediaKind.Live; break;
            case vod: kind = M3UMediaKind.Vod; break;
            case unknown: kind = M3UMediaKind.Unknown; break;
            case automatic: kind = null; break;
            default: return;
        }

        if (selected.Length > 1 && System.Windows.MessageBox.Show(
            $"Aplicar '{choice}' a todos os {selected.Length:N0} itens marcados e visíveis, " +
            "inclusive os que já têm classificação?\nA classificação original automática pode ser restaurada.",
            "Confirmar classificação", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        foreach (var item in selected)
            item.ManualMediaKind = kind;

        int eligible = selected.Count(x => CatalogSyncProtocol.IsApproved(CatalogSyncItem.FromEntry(x)));
        EntriesList.Items.Refresh();
        StatusMessage = $"Classificação aplicada: {selected.Length:N0} | Elegíveis para CentralHub: {eligible:N0}.";
    }
}
