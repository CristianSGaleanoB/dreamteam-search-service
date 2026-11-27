using Microsoft.Extensions.Options;

namespace SearchService.Infrastructure.SearchEngine;

public interface ISearchEngineTransport
{
    Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken);
}

public sealed class SearchEngineConnectionException() : Exception("Search engine connection failed.");

public sealed class SearchEngineResponseLimitException()
    : InvalidOperationException("Search engine response exceeded the configured limit.");

public sealed class SearchEngineTransport(HttpClient client, IOptions<SearchEngineOptions> options) : ISearchEngineTransport, IDisposable
{
    public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var baseAddress = client.BaseAddress ?? throw new InvalidOperationException("Search engine endpoint is not configured.");
        var target = request.RequestUri is null ? baseAddress : new Uri(baseAddress, request.RequestUri);
        if (target.Scheme != baseAddress.Scheme || target.Host != baseAddress.Host || target.Port != baseAddress.Port || !string.IsNullOrEmpty(target.UserInfo))
        {
            throw new InvalidOperationException("Search engine requests must use the configured origin.");
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(options.Value.TimeoutSeconds));
        HttpResponseMessage? response = null;
        try
        {
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (!response.IsSuccessStatusCode)
            {
                response.Content.Dispose();
                response.Content = new ByteArrayContent([]);
                return response;
            }

            if (response.Content.Headers.ContentLength > options.Value.MaxResponseBytes)
            {
                throw new SearchEngineResponseLimitException();
            }

            using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(chunk, deadline.Token)) != 0)
            {
                if (buffer.Length + read > options.Value.MaxResponseBytes)
                {
                    throw new SearchEngineResponseLimitException();
                }

                await buffer.WriteAsync(chunk.AsMemory(0, read), deadline.Token);
            }
            var content = new ByteArrayContent(buffer.ToArray());
            foreach (var header in response.Content.Headers)
            {
                content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            response.Content.Dispose();
            response.Content = content;
            return response;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            response?.Dispose();
            throw new TimeoutException("Search engine request exceeded its deadline.");
        }
        catch (HttpRequestException)
        {
            response?.Dispose();
            throw new SearchEngineConnectionException();
        }
        catch (IOException)
        {
            response?.Dispose();
            throw new SearchEngineConnectionException();
        }
        catch
        {
            response?.Dispose();
            throw;
        }
    }

    public void Dispose() => client.Dispose();
}
