using System.Net;
using Inferno.Common.Models;
using Inferno.Common.Proxies;

namespace Inferno.Tests
{
    public class SmokerProxyTests
    {
        private sealed class TrackedResponse : HttpResponseMessage
        {
            public bool Disposed { get; private set; }
            public TrackedResponse(HttpStatusCode code, string body) : base(code)
            {
                Content = new StringContent(body);
            }
            protected override void Dispose(bool disposing)
            {
                Disposed = true;
                base.Dispose(disposing);
            }
        }

        private sealed class StubHandler(HttpStatusCode code, string body) : HttpMessageHandler
        {
            public List<TrackedResponse> Responses { get; } = new();
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var r = new TrackedResponse(code, body);
                Responses.Add(r);
                return Task.FromResult<HttpResponseMessage>(r);
            }
        }

        [Fact]
        public async Task FailedRequest_DisposesTheResponse()
        {
            // #16: EnsureSuccessStatusCode threw before the response was disposed.
            var handler = new StubHandler(HttpStatusCode.Forbidden, "");
            using var proxy = new SmokerProxy(handler);

            await Assert.ThrowsAsync<HttpRequestException>(() => proxy.SetModeAsync(SmokerMode.Ready));

            Assert.True(Assert.Single(handler.Responses).Disposed);
        }

        [Fact]
        public async Task SuccessfulRequest_ReturnsTheBodyAndDisposesTheResponse()
        {
            var handler = new StubHandler(HttpStatusCode.OK, "3");
            using var proxy = new SmokerProxy(handler);

            Assert.Equal(3, await proxy.GetPValueAsync());
            Assert.True(Assert.Single(handler.Responses).Disposed);
        }
    }
}
