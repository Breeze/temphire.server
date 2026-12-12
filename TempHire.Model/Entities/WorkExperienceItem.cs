using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace TempHire.Model;

/// <summary>Ported from <c>DomainModel/WorkExperienceItem.cs</c>.</summary>
public class WorkExperienceItem : AuditEntityBase, IHasRoot<StaffingResource>
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid Id { get; set; }

    /// <summary>When the job started.  Required: a non-nullable column, which Breeze requires too.</summary>
    public DateOnly From { get; set; }

    /// <summary>When the job ended, after <see cref="From"/>; null while it is the person's current job.</summary>
    public DateOnly? To { get; set; }

    [Required]
    [MaxLength(200)]
    public string PositionTitle { get; set; }

    [Required]
    [MaxLength(200)]
    public string Company { get; set; }

    [Required]
    [MaxLength(200)]
    public string Location { get; set; }

    [Required]
    public string Description { get; set; }

    public Guid StaffingResourceId { get; set; }

    public StaffingResource StaffingResource { get; set; }

    [NotMapped]
    public StaffingResource Root => StaffingResource;
}
