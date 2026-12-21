using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MeuGestorVODs;

internal sealed record CatalogSyncReceipt(int Inserted, int Updated, bool Replayed);
internal sealed class CatalogSyncException : Exception
{
    public CatalogSyncException(string message) : base(message) { }
}

internal static class CatalogSyncClient
{
    public static async Task<int> TestAsync(CatalogConnection connection, CancellationToken ct)
    {
        try
        {
            using var handler = new HttpClientHandler
            {
                AllowAutoRedirect = false, UseProxy = false, CheckCertificateRevocationList = true
            };
            using var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 65536
            };
            using var request = new HttpRequestMessage(HttpMethod.Get, connection.SummaryUrl);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", connection.Token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await client.SendAsync(request, ct);
            if (response.StatusCode != HttpStatusCode.OK)
                throw new CatalogSyncException($"CentralHub retornou HTTP {(int)response.StatusCode}.");
            using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            int total = result.RootElement.GetProperty("total").GetInt32();
            if (!result.RootElement.GetProperty("ok").GetBoolean() || total < 0)
                throw new CatalogSyncException("Resposta de catálogo inválida.");
            return total;
        }
        catch (CatalogSyncException) { throw; }
        catch (Exception)
        {
            throw new CatalogSyncException("Não foi possível validar a conexão HTTPS e a credencial.");
        }
    }

    public static async Task<CatalogSyncReceipt> SendAsync(CatalogConnection connection, CatalogSyncBatch batch, CancellationToken ct)
    {
        try
        {
            using var handler = new HttpClientHandler {
                AllowAutoRedirect = false, UseProxy = false, CheckCertificateRevocationList = true
            };
            using var client = new HttpClient(handler) {
                Timeout = TimeSpan.FromSeconds(25), MaxResponseContentBufferSize = 65536
            };

            // Reuse the same serialized bytes AND batch id on ambiguous failures.
            for (int attempt = 1; attempt <= 2; attempt++)
            {
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Post, connection.BatchesUrl);
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", connection.Token);
                    req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                    req.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
                    req.Content = new ByteArrayContent(batch.Body);
                    req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                    using var res = await client.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
                    if ((int)res.StatusCode >= 500 && attempt == 1) {
                        await Task.Delay(750, ct); continue;
                    }
                    if (res.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Created))
                        throw new CatalogSyncException($"CentralHub retornou HTTP {(int)res.StatusCode}; lote não confirmado.");
                    using var result = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
                    var d = result.RootElement;
                    int inserted = d.GetProperty("inserted").GetInt32();
                    int updated = d.GetProperty("updated").GetInt32();
                    bool replayed = d.GetProperty("replayed").GetBoolean();
                    if (!d.GetProperty("ok").GetBoolean() ||
                        inserted < 0 || updated < 0 ||
                        (long)inserted + updated != batch.Count ||
                        replayed != (res.StatusCode == HttpStatusCode.OK))
                        throw new CatalogSyncException("Resposta do catálogo não confirmada.");
                    return new CatalogSyncReceipt(inserted, updated, replayed);
                }
                catch (HttpRequestException) when (attempt == 1 && !ct.IsCancellationRequested)
                {
                    await Task.Delay(750, ct);
                }
                catch (TaskCanceledException) when (attempt == 1 && !ct.IsCancellationRequested)
                {
                    await Task.Delay(750, ct);
                }
            }
            throw new CatalogSyncException("A comunicação com a VM não foi confirmada.");
        }
        catch (CatalogSyncException) { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) {
            // Never expose exception text, URL credentials, headers or body in the UI.
            throw new CatalogSyncException("Não foi possível confirmar o envio. Confira a conexão e a credencial.");
        }
    }
}