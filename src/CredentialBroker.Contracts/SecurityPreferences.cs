namespace CredentialBroker.Contracts;

public sealed record SecurityPreferences(
    string Revision = "initial",
    bool VerifyOpen = false, bool VerifyEdits = false, bool VerifyPairing = false,
    int IdleMinutes = 15, bool AllowProdConversation = false,
    ApprovalMode LocalTest = ApprovalMode.Auto, ApprovalMode Dev = ApprovalMode.Auto,
    ApprovalMode Sandbox = ApprovalMode.Auto, ApprovalMode Staging = ApprovalMode.Manual,
    ApprovalMode Prod = ApprovalMode.Identity, ApprovalMode ProdAdmin = ApprovalMode.Identity)
{
    public ApprovalMode Minimum(BrokerEnvironment environment) => environment switch
    {
        BrokerEnvironment.LocalTest => LocalTest, BrokerEnvironment.Dev => Dev,
        BrokerEnvironment.Sandbox => Sandbox, BrokerEnvironment.Staging => Staging,
        BrokerEnvironment.Prod => Prod, BrokerEnvironment.ProdAdmin => ProdAdmin,
        _ => throw new ArgumentOutOfRangeException(nameof(environment))
    };

    public bool Valid() => !string.IsNullOrWhiteSpace(Revision) && IdleMinutes is 1 or 5 or 15 or 30 or 60 &&
        Enum.GetValues<BrokerEnvironment>().All(e => Enum.IsDefined(Minimum(e))) &&
        Prod != ApprovalMode.Auto && ProdAdmin == ApprovalMode.Identity;
}

public sealed record SecurityStatus(SecurityPreferences Preferences, string Provider, bool? Available);
