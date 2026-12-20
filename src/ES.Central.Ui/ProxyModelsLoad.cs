using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace ES.Central.Ui
{
    /// <summary>
    /// Loads the model list for every distinct proxy URL CONCURRENTLY and reports each proxy as it
    /// finishes.
    ///
    /// ⚠️ Why concurrent and reporting: a dead proxy answers slowly (or only at its transport timeout).
    /// The Engine page used to await each proxy in sequence before it loaded any agent, so one unreachable
    /// URL made the whole page look empty for a long time. Starting them together lets every live proxy's
    /// models appear at once, while the page shows which URLs are still being asked.
    /// </summary>
    public static class ProxyModelsLoad
    {
        public static async Task LoadAllAsync(
            IProxyHost proxies,
            IReadOnlyList<string> urls,
            Action<string> started,
            Action<string, List<ProxyModelRow>> loaded,
            Action<string, Exception> failed,
            Action<string> finished)
        {
            List<string> distinct = (urls ?? Array.Empty<string>())
                .Where(url => !string.IsNullOrWhiteSpace(url))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (string url in distinct)
                started?.Invoke(url);

            var tasks = distinct
                .Select(url => LoadOneAsync(proxies, url, loaded, failed, finished))
                .ToList();

            await Task.WhenAll(tasks);
        }

        private static async Task LoadOneAsync(
            IProxyHost proxies,
            string url,
            Action<string, List<ProxyModelRow>> loaded,
            Action<string, Exception> failed,
            Action<string> finished)
        {
            try
            {
                List<ProxyModelRow> models = await proxies.ModelsAsync(url);

                loaded?.Invoke(url, models ?? new List<ProxyModelRow>());
            }
            catch (Exception exc)
            {
                // One failed proxy is reported for its own URL; it must not stop the other URLs.
                failed?.Invoke(url, exc);
            }
            finally
            {
                finished?.Invoke(url);
            }
        }
    }
}
