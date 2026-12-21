using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace MeuGestorVODs;

public static class VlcPlayback
{
    // Leave ample space below the Windows CreateProcess command line limit.
    private const int CommandBudget = 28000;

    public static ProcessStartInfo BuildStartInfo(string executable, IEnumerable<M3UEntry> visibleEntries)
    {
        if (!Path.IsPathFullyQualified(executable) ||
            !string.Equals(Path.GetFileName(executable), "vlc.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Selecione o executavel vlc.exe instalado no computador.");

        var urls = visibleEntries.Where(e => e.IsSelected).Select(e => e.Url)
            .Distinct(StringComparer.Ordinal).ToList();
        if (urls.Count == 0)
            throw new InvalidOperationException("Marque pelo menos um item visivel para reproduzir no VLC.");

        // Never pass MRL options, local files, commands or control characters from a playlist.
        foreach (var url in urls)
        {
            if (string.IsNullOrWhiteSpace(url) || url != url.Trim() ||
                url.Any(c => char.IsControl(c) || c == '"' || c == '\\') ||
                !Uri.TryCreate(url, UriKind.Absolute, out var uri) || string.IsNullOrWhiteSpace(uri.Host) ||
                uri.Scheme is not ("http" or "https" or "rtsp" or "rtmp" or "udp"))
                throw new InvalidOperationException("A selecao contem um link invalido ou protocolo nao suportado pelo VLC. Revise os itens marcados.");
        }

        // A conservative upper bound accounts for quoting even when URLs contain spaces.
        const string newInstance = "--no-one-instance";
        const string recentFilter = "--qt-recentplay-filter=.*";
        long estimatedLength = 2L * executable.Length + 4 + newInstance.Length + recentFilter.Length + 8;
        foreach (var url in urls) estimatedLength += 2L * url.Length + 3;
        if (estimatedLength > CommandBudget)
            throw new InvalidOperationException("Selecao muito grande para abrir de uma vez. Filtre a lista e marque menos links.");

        var info = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            UseShellExecute = false
        };
        info.ArgumentList.Add(newInstance);
        // Filter newly opened URLs without clearing the user's existing VLC history.
        info.ArgumentList.Add(recentFilter);
        foreach (var url in urls) info.ArgumentList.Add(url);
        return info;
    }
}
