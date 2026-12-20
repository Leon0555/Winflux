namespace AppRoute.Desktop;

// The pipe implementation verifies the service identity before sending any request.
internal interface IBrokerTransport
{
    Task<byte[]> Exchange(byte[] request);
}
