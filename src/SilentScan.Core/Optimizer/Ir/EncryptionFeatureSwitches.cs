namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct EncryptionFeatureSwitches(bool EnclaveSwitch, bool RichQuerySwitch, byte ServerOverrideByte0F, byte ServerOverrideByte60E)
{
    private const byte EnclaveOverride = 0x04;

    private const byte RichQueryOverride = 0x80;

    private const byte RichQueryBlock = 0x02;

    public bool EnclaveRulesEnabled => EnclaveSwitch || (ServerOverrideByte0F & EnclaveOverride) != 0;

    public bool RichQueriesEnabled =>
        (RichQuerySwitch || (ServerOverrideByte0F & RichQueryOverride) != 0) && (ServerOverrideByte60E & RichQueryBlock) == 0;
}
