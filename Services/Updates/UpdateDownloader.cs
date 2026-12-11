using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace PokeQuad.Services.Updates;

public sealed class UpdateDownloadException(string reason, Exception? inner = null) : Exception(reason, inner)
{
    public string Reason { get; } = reason;
}

/// <summary>
/// Streams release assets over the allowed transport only. Redirects are followed by hand (at most five), and every
/// hop must pass <see cref="UpdateTransportPolicy"/>. The installer is written to <c>name.partial</c> with a running
/// SHA-256; only an exact size and hash match is renamed (atomically, same folder) to its final name, carrying the
/// Internet zone mark so Windows SmartScreen still evaluates it.
/// </summary>
public sealed class UpdateDownloader : IDisposable
{
    public const int MaxRedirects = 5;
    private readonly HttpClient _client;
    private readonly UpdateTransportPolicy _policy;
    private readonly TimeSpan _idleTimeout;
    private readonly TimeSpan _totalTimeout;

    public UpdateDownloader(UpdateTransportPolicy policy, HttpMessageHandler? handler = null, TimeSpan? idleTimeout = null,
        TimeSpan? totalTimeout = null)
    {
        _policy = policy;
        _idleTimeout = idleTimeout ?? TimeSpan.FromSeconds(30);
        _totalTimeout = totalTimeout ?? TimeSpan.FromMinutes(30);
        _client = new HttpClient(handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(20),
            UseCookies = false,
            UseProxy = true,
        }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>A small document (the manifest), read entirely into memory with a hard size cap.</summary>
    public async Task<byte[]> DownloadSmallAsync(Uri uri, int maxBytes, CancellationToken cancellationToken)
    {
        using var total = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        total.CancelAfter(_idleTimeout);
        using HttpResponseMessage response = await SendAsync(uri, total.Token).ConfigureAwait(false);
        if (response.Content.Headers.ContentLength is long declared && declared > maxBytes) throw new UpdateDownloadException("download-too-large");
        await using Stream stream = await response.Content.ReadAsStreamAsync(total.Token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, total.Token).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > maxBytes) throw new UpdateDownloadException("download-too-large");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    /// <summary>Downloads the installer into <paramref name="directory"/> and returns the verified final path.</summary>
    public async Task<string> DownloadInstallerAsync(Uri uri, UpdateFolder folder, string fileName, long expectedSize,
        byte[] expectedSha256, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        if (expectedSize <= 0 || expectedSize > UpdateManifest.MaxInstallerBytes) throw new UpdateDownloadException("download-too-large");
        folder.EnsureSafe();
        folder.RequireFreeSpace(expectedSize);
        string partial = folder.PathFor(fileName + ".partial");
        string final = folder.PathFor(fileName);
        folder.DeleteFileIfPresent(partial);

        using var total = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        total.CancelAfter(_totalTimeout);
        bool complete = false;
        try
        {
            using HttpResponseMessage response = await SendAsync(uri, total.Token).ConfigureAwait(false);
            if (response.Content.Headers.ContentLength is long declared && declared != expectedSize)
                throw new UpdateDownloadException("download-size-mismatch");
            await using Stream source = await response.Content.ReadAsStreamAsync(total.Token).ConfigureAwait(false);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long received = 0;
            await using (var target = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920,
                             FileOptions.Asynchronous))
            {
                byte[] buffer = new byte[81920];
                while (true)
                {
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(total.Token);
                    idle.CancelAfter(_idleTimeout);
                    int read;
                    try { read = await source.ReadAsync(buffer, idle.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (!total.IsCancellationRequested)
                    {
                        throw new UpdateDownloadException("download-stalled");
                    }
                    if (read == 0) break;
                    received += read;
                    if (received > expectedSize) throw new UpdateDownloadException("download-size-mismatch");
                    hash.AppendData(buffer, 0, read);
                    await target.WriteAsync(buffer.AsMemory(0, read), total.Token).ConfigureAwait(false);
                    progress?.Report(received);
                }
                await target.FlushAsync(total.Token).ConfigureAwait(false);
                target.Flush(flushToDisk: true);
            }
            if (received != expectedSize) throw new UpdateDownloadException("download-size-mismatch");
            if (!CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), expectedSha256))
                throw new UpdateDownloadException("download-hash-mismatch");

            // Mark of the Web: the same Internet zone a browser download gets, so SmartScreen evaluates the installer.
            File.WriteAllText(partial + ":Zone.Identifier",
                $"[ZoneTransfer]\r\nZoneId=3\r\nHostUrl={uri.GetLeftPart(UriPartial.Path)}\r\n", Encoding.ASCII);
            folder.RequireRegularFile(partial);
            folder.DeleteFileIfPresent(final);
            File.Move(partial, final, overwrite: false);
            complete = true;
            return final;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new UpdateDownloadException("download-timeout");
        }
        catch (HttpRequestException error)
        {
            throw new UpdateDownloadException("download-network", error);
        }
        catch (IOException error) when (error is not FileNotFoundException)
        {
            throw new UpdateDownloadException("download-io", error);
        }
        finally
        {
            if (!complete) folder.DeleteFileIfPresent(partial);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(Uri uri, CancellationToken cancellationToken)
    {
        Uri current = uri;
        for (int hop = 0; hop <= MaxRedirects; hop++)
        {
            if (!_policy.IsAllowed(current)) throw new UpdateDownloadException(hop == 0 ? "download-url" : "download-redirect");
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            request.Headers.UserAgent.ParseAdd($"DRIFTR/{UpdateChecker.CurrentVersionText}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
            HttpResponseMessage response;
            try
            {
                response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException error)
            {
                throw new UpdateDownloadException("download-network", error);
            }
            int status = (int)response.StatusCode;
            if (status is 301 or 302 or 303 or 307 or 308)
            {
                Uri? location = response.Headers.Location;
                response.Dispose();
                if (location is null) throw new UpdateDownloadException("download-redirect");
                current = location.IsAbsoluteUri ? location : new Uri(current, location);
                continue;
            }
            if (status != 200)
            {
                response.Dispose();
                throw new UpdateDownloadException("download-http");
            }
            return response;
        }
        throw new UpdateDownloadException("download-redirect");
    }

    public void Dispose() => _client.Dispose();
}
