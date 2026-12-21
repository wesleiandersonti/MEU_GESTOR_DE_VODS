using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MeuGestorVODs;

// No endpoint or credential is bundled with the application.
internal sealed class CatalogConnection
{
    internal const string CatalogPath = "/centralhub/api/gestor-vods/v1/catalog";
    public Uri Origin { get; }
    internal string Token { get; }
    public Uri SummaryUrl => new(Origin, CatalogPath + "/summary");
    public Uri BatchesUrl => new(Origin, CatalogPath + "/batches");

    internal CatalogConnection(string origin, string token)
    {
        if (!Uri.TryCreate(origin.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || string.IsNullOrWhiteSpace(uri.Host) ||
            uri.AbsolutePath != "/" || uri.UserInfo.Length != 0 ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new CatalogSyncException("Informe somente o endereço HTTPS da CentralHub, incluindo a porta se necessário.");
        if (token.Length != 64 || !token.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            throw new CatalogSyncException("Credencial de catálogo inválida.");
        Origin = new Uri(uri.GetLeftPart(UriPartial.Authority) + "/");
        Token = token;
    }
}

internal static class CatalogConnectionSettings
{
    private static string Folder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MeuGestorVODs-CentralHub");
    private static string SettingsPath => Path.Combine(Folder, "catalog-settings.dpapi");
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("MeuGestorVODs/CentralHub/catalog/v1");

    internal static CatalogConnection? Load()
    {
        if (!File.Exists(SettingsPath)) return null;
        byte[]? clear = null;
        try
        {
            clear = ProtectedData.Unprotect(File.ReadAllBytes(SettingsPath), Entropy, DataProtectionScope.CurrentUser);
            using var doc = JsonDocument.Parse(clear);
            return new CatalogConnection(doc.RootElement.GetProperty("origin").GetString()!,
                doc.RootElement.GetProperty("token").GetString()!);
        }
        catch (Exception) { throw new CatalogSyncException("Configuração CentralHub inválida. Abra o menu CentralHub e configure novamente."); }
        finally { if (clear != null) CryptographicOperations.ZeroMemory(clear); }
    }

    // Explicit, non-destructive import from the previous pilot. The UI confirms the destination before testing.
    internal static CatalogConnection? LoadLegacy()
    {
        var legacy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MeuGestorVODs-CentralHub-LAB");
        var config = Path.Combine(legacy, "catalog-connection.json");
        var secret = Path.Combine(legacy, "catalog-token.dpapi");
        if (!File.Exists(config) || !File.Exists(secret)) return null;
        byte[]? clear = null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(config));
            var root = doc.RootElement;
            if (root.GetProperty("api_version").GetString() != "1.0" ||
                root.GetProperty("scope").GetString() != "catalog:write" ||
                !Uri.TryCreate(root.GetProperty("summary_url").GetString(), UriKind.Absolute, out var summary))
                throw new CatalogSyncException("Configuração anterior incompatível.");
            clear = ProtectedData.Unprotect(File.ReadAllBytes(secret), null, DataProtectionScope.CurrentUser);
            var connection = new CatalogConnection(summary.GetLeftPart(UriPartial.Authority), Encoding.UTF8.GetString(clear));
            if (!string.Equals(summary.AbsoluteUri, connection.SummaryUrl.AbsoluteUri, StringComparison.Ordinal) ||
                summary.UserInfo.Length != 0 ||
                !string.Equals(root.GetProperty("batches_url").GetString(), connection.BatchesUrl.AbsoluteUri, StringComparison.Ordinal))
                throw new CatalogSyncException("Endpoints anteriores incompatíveis.");
            return connection;
        }
        catch (CatalogSyncException) { throw; }
        catch (Exception) { throw new CatalogSyncException("Não foi possível abrir a credencial anterior."); }
        finally { if (clear != null) CryptographicOperations.ZeroMemory(clear); }
    }

    internal static void Save(CatalogConnection connection)
    {
        byte[] clear = JsonSerializer.SerializeToUtf8Bytes(new
        {
            origin = connection.Origin.GetLeftPart(UriPartial.Authority),
            token = connection.Token
        });
        string? temporary = null;
        try
        {
            byte[] secret = ProtectedData.Protect(clear, Entropy, DataProtectionScope.CurrentUser);
            Directory.CreateDirectory(Folder);
            temporary = Path.Combine(Folder, Guid.NewGuid().ToString("N") + ".tmp");
            File.WriteAllBytes(temporary, secret);
            File.Move(temporary, SettingsPath, overwrite: true);
        }
        catch (Exception) { throw new CatalogSyncException("Não foi possível salvar a configuração protegida."); }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
            if (temporary != null) { try { File.Delete(temporary); } catch { } }
        }
    }
}
