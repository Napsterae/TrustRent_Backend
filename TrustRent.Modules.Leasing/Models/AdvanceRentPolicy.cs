using System.ComponentModel.DataAnnotations;

namespace TrustRent.Modules.Leasing.Models;

// One settings row. Each new agreement copies its allocation so edits cannot move an existing payment.
public class AdvanceRentPolicy
{
    public int Id { get; set; } = 1;
    public bool PermanentAtStart { get; set; } = true;
    public bool TemporaryAtStart { get; set; } = true;
    public string LandlordActivationMode { get; set; } = "Credit";
    public int LandlordCreditDays { get; set; } = 30;
    public string ActivationMode { get; set; } = "Credit";
    public int CreditDays { get; set; } = 30;
    public string MutualExitMode { get; set; } = "Prorate";
    public int HandoverDays { get; set; } = 14;
    public bool PayoutAtPublication { get; set; }
    public string PermanentOwnershipStage { get; set; } = "Optional";
    public string TemporaryOwnershipStage { get; set; } = "Optional";
    public string OwnershipEvidence { get; set; } = "Either";
    public int OwnershipValidityDays { get; set; } = 180;
    public int MinimumReadConfidence { get; set; }
    public int SetupReminderDays { get; set; } = 7;
    public TrustRent.Shared.Models.OwnershipRequirement? Requirement(TrustRent.Shared.Models.LeaseRegime? regime, bool publishing)
    {
        var stage = regime == TrustRent.Shared.Models.LeaseRegime.NonPermanentHousing
            ? TemporaryOwnershipStage : PermanentOwnershipStage;
        return stage == "Optional" || publishing && stage != "Publication"
            ? null : new(OwnershipEvidence, OwnershipValidityDays, MinimumReadConfidence);
    }

    [ConcurrencyCheck] public int Revision { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public Guid? UpdatedBy { get; set; }
}
