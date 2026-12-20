using CredentialBroker.Transport;

namespace CredentialBroker.BrokerHost;

public sealed record BrokerHostInfo(
    string Version,
    string Platform,
    string SecurityProfile,
    string KeyProtector,
    LocalTransportEndpoint PublicEndpoint,
    LocalTransportEndpoint AdminEndpoint);
