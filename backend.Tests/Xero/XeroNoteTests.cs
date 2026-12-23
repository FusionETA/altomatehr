using System.Net;
using AltomateHR.Api.Modules.Xero;
using Microsoft.Extensions.Options;

namespace AltomateHR.Api.Tests.Xero;

// The History & Notes request, as Xero's API spec documents it. No network.
public class XeroNoteTests
{
    [Theory]
    [InlineData(XeroAttachTarget.Invoice, "https://api.xero.com/api.xro/2.0/Invoices/id-1/History")]
    [InlineData(XeroAttachTarget.BankTransaction, "https://api.xero.com/api.xro/2.0/BankTransactions/id-1/History")]
    public async Task PutsTheNoteOnTheRecordsHistory(XeroAttachTarget target, string url)
    {
        var http = new Recorder(HttpStatusCode.OK);
        var client = new XeroClient(new HttpClient(http), Options.Create(new XeroOptions()));

        await client.AddNoteAsync("token", "tenant-1", "id-1", target, "Approved by Siti");

        Assert.Equal(HttpMethod.Put, http.Method);
        Assert.Equal(url, http.Url);
        Assert.Equal("tenant-1", http.Tenant);
        Assert.Equal("""{"HistoryRecords":[{"Details":"Approved by Siti"}]}""", http.Body);
    }

    [Fact]
    public async Task ARefusalIsRaisedForTheServiceToLog()
    {
        var client = new XeroClient(
            new HttpClient(new Recorder(HttpStatusCode.Forbidden)), Options.Create(new XeroOptions()));

        await Assert.ThrowsAsync<XeroConnectionException>(() =>
            client.AddNoteAsync("token", "tenant-1", "id-1", XeroAttachTarget.Invoice, "x"));
    }

    private sealed class Recorder(HttpStatusCode status) : HttpMessageHandler
    {
        public HttpMethod? Method { get; private set; }
        public string? Url { get; private set; }
        public string? Tenant { get; private set; }
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Method = request.Method;
            Url = request.RequestUri!.ToString();
            Tenant = request.Headers.GetValues("xero-tenant-id").Single();
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status) { Content = new StringContent("{}") };
        }
    }
}
