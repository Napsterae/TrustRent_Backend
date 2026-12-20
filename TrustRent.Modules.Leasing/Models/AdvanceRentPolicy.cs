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
    [ConcurrencyCheck] public int Revision { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public Guid? UpdatedBy { get; set; }
}
