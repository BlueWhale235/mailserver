using DnsClient;
using MimeKit.Cryptography;

namespace MailServer.Infrastructure;

internal sealed class InboundAuthenticationDns(LookupClient dns) : IDnsResolver
{
    public DnsTxtResponse QueryTxt(string domain, CancellationToken cancellationToken = default) =>
        QueryTxtAsync(domain, cancellationToken).GetAwaiter().GetResult();

    public async Task<DnsTxtResponse> QueryTxtAsync(string domain, CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await dns.QueryAsync(domain, QueryType.TXT, QueryClass.IN, cancellationToken);
            return response.Header.ResponseCode switch
            {
                DnsHeaderResponseCode.NoError => new DnsTxtResponse(
                    response.Answers.TxtRecords().Select(record => string.Concat(record.Text))),
                DnsHeaderResponseCode.NotExistentDomain => new DnsTxtResponse(DnsQueryStatus.NonExistentDomain),
                _ => new DnsTxtResponse(DnsQueryStatus.TemporaryFailure)
            };
        }
        catch (DnsResponseException exception)
        {
            return new DnsTxtResponse(exception.Code == DnsResponseCode.NotExistentDomain
                ? DnsQueryStatus.NonExistentDomain
                : DnsQueryStatus.TemporaryFailure);
        }
    }
}
