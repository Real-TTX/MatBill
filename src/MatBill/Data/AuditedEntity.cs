namespace MatBill.Data;

/// <summary>State of a record that can be deleted "softly": the row stays, the application no longer sees it.</summary>
public enum UpdateState : short
{
    Deleted = 0,
    Created = 1,
    Updated = 2,
}

/// <summary>Every table has a bigint <c>Id</c> and the four audit columns, which <see cref="MbDbContext"/> fills on save.</summary>
public abstract class AuditedEntity
{
    public long Id { get; set; }

    public DateTime CreateDate { get; set; }

    public long? CreateUserId { get; set; }

    public DateTime UpdateDate { get; set; }

    public long? UpdateUserId { get; set; }
}

/// <summary>
/// A record with <see cref="UpdateState"/>: 0 = deleted, 1 = created, 2 = updated. A delete through the context only sets the state;
/// a global query filter hides deleted rows.
/// </summary>
public interface ISoftDeletable
{
    UpdateState UpdateState { get; set; }
}

/// <summary>
/// A record that an app (ThixBill, through <c>/api/app/v1</c>) knows by a GUID of its own: unique, made for every row (the column defaults to
/// <c>gen_random_uuid()</c>), and chosen by the app for a record it made offline (a PUT of an unknown id creates the record with that id).
/// Its revision is the ticks of <see cref="AuditedEntity.UpdateDate"/>, which <see cref="MbDbContext"/> keeps strictly growing.
/// </summary>
public interface IAppRecord
{
    Guid AppId { get; set; }
}
