using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace TempHire.Model;

/// <summary>Ported from <c>DomainModel/PhoneNumber.cs</c>.</summary>
public class PhoneNumber : AuditEntityBase, IHasRoot<StaffingResource>
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid Id { get; set; }

    /// <summary>
    /// The whole U.S. number, area code included, in any of the formats the format rule accepts
    /// (<c>PHONE_NUMBER_FORMAT</c> in the validation metadata), and stored as <c>(206) 555-1234</c>:
    /// the clients rewrite a valid one that way when the user leaves the field, and the server's
    /// save interceptor writes every phone number it saves that way too
    /// (<c>TempHire.Server/PhoneNumbers/PhoneNumberFormatter</c>).  The original kept the area code
    /// in a field of its own.
    /// </summary>
    [Required]
    [StringLength(20)]
    public string Number { get; set; }

    public Guid PhoneNumberTypeId { get; set; }

    public Guid StaffingResourceId { get; set; }

    public bool Primary { get; set; }

    public StaffingResource StaffingResource { get; set; }

    public PhoneNumberType PhoneNumberType { get; set; }

    [NotMapped]
    public StaffingResource Root => StaffingResource;
}
