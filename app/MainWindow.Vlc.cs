using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;

namespace MeuGestorVODs;

public partial class MainWindow
{
    private string? _vlcPlaybackExecutable;

    private void PlayMarkedInVlc_Click(object sender, RoutedEventArgs e)
    {
        PlayVlcEntries(FilteredEntries.Where(item => item.IsSelected).ToList());
    }

    private void PlayVlcEntries(IReadOnlyList<M3UEntry> selected)
    {
        if (selected.Count == 0)
        {
            System.Windows.MessageBox.Show(this, "Marque pelo menos um item da lista para reproduzir.",
                "Reproduzir no VLC", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var executable = FindVlcPlaybackExecutable();
        if (executable == null)
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "VLC nao encontrado nas pastas padrao. Selecione vlc.exe",
                FileName = "vlc.exe",
                Filter = "VLC Media Player (vlc.exe)|vlc.exe",
                CheckFileExists = true,
                Multiselect = false
            };
            if (dialog.ShowDialog(this) != true) return;
            executable = dialog.FileName;
        }

        ProcessStartInfo info;
        try { info = VlcPlayback.BuildStartInfo(executable, selected); }
        catch (InvalidOperationException ex)
        {
            System.Windows.MessageBox.Show(this, ex.Message, "Reproduzir no VLC",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            using var process = Process.Start(info);
            if (process == null) throw new InvalidOperationException();
            _vlcPlaybackExecutable = executable;
            StatusMessage = $"VLC iniciado com {info.ArgumentList.Count - 2} link(s). O resultado do checker nao foi alterado.";
        }
        catch (Exception)
        {
            _vlcPlaybackExecutable = null;
            // Do not expose original provider URLs or credentials in an error dialog.
            System.Windows.MessageBox.Show(this, "Nao foi possivel iniciar o VLC. Confira a instalacao e tente novamente.",
                "Reproduzir no VLC", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private string? FindVlcPlaybackExecutable()
    {
        if (_vlcPlaybackExecutable != null && File.Exists(_vlcPlaybackExecutable))
            return _vlcPlaybackExecutable;
        foreach (var folder in new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
        })
        {
            if (string.IsNullOrWhiteSpace(folder)) continue;
            var path = Path.Combine(folder, "VideoLAN", "VLC", "vlc.exe");
            if (File.Exists(path)) return path;
        }
        return null;
    }
}
