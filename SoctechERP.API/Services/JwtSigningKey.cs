namespace SoctechERP.API.Services
{
    public sealed class JwtSigningKey
    {
        public JwtSigningKey(byte[] value) => Value = value;

        public byte[] Value { get; }
    }
}
