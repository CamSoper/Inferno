
using System.Text;
using Inferno.Common.Models;
using System.Text.Json;

namespace Inferno.Common.Proxies
{
    /// <summary>
    /// Proxy to invoke the Smoker API
    /// </summary>
    public class SmokerProxy : IDisposable
    {

        private HttpClient _client;

        public SmokerProxy() : this(new HttpClientHandler())
        {
        }

        /// <summary>For tests: send requests through the given handler.</summary>
        public SmokerProxy(HttpMessageHandler handler)
        {
            // Bound every call so a hung API can't stall a caller indefinitely
            // (e.g. the MQTT bridge's state loop).
            _client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        }

        private bool disposedValue;

        public async Task<SmokerStatus> GetStatusAsync() 
        {
            string body = await InfernoApiRequestAsync(SmokerEndpoint.status);
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            return JsonSerializer.Deserialize<SmokerStatus>(body, options) ?? new SmokerStatus();
        }

        public async Task SetSetPointAsync(int setPoint)
        {
            await InfernoApiRequestAsync(SmokerEndpoint.setpoint, setPoint.ToString());
        }
        
        public async Task SetPValueAsync(int pValue)
        {
            await InfernoApiRequestAsync(SmokerEndpoint.pvalue, pValue.ToString());
        }

        public async Task<int> GetPValueAsync() 
        {
            string body = await InfernoApiRequestAsync(SmokerEndpoint.pvalue);
            return int.TryParse(body, out int pValue) ? pValue : 0;
        }

        public async Task SetModeAsync(SmokerMode smokerMode)
        {
            await InfernoApiRequestAsync(SmokerEndpoint.mode, $"\"{smokerMode}\"");
        }

        /// <summary>
        /// Sends one request and returns the response body. The response is disposed
        /// on every path, including when EnsureSuccessStatusCode throws (#16).
        /// </summary>
        private async Task<string> InfernoApiRequestAsync(SmokerEndpoint endpoint, string content = "")
        {
            Uri requestUri = new Uri($"http://127.0.0.1:5000/api/{endpoint}");

            using HttpResponseMessage result = string.IsNullOrEmpty(content)
                ? await _client.GetAsync(requestUri)
                : await PostAsync(requestUri, content);
            result.EnsureSuccessStatusCode();
            return await result.Content.ReadAsStringAsync();
        }

        private async Task<HttpResponseMessage> PostAsync(Uri requestUri, string content)
        {
            using HttpContent requestBody = new StringContent(content, Encoding.UTF8, "application/json");
            return await _client.PostAsync(requestUri, requestBody);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (!disposedValue)
            {
                if (disposing)
                {
                    _client.Dispose();
                }
                disposedValue = true;
            }
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }
    }
}