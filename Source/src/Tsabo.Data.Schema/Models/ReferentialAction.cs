namespace Tsabo.Data.Schema;

/// <summary>
/// The action a database takes on referencing rows when the referenced row is deleted.
/// </summary>
public enum ReferentialAction
{
    NoAction,
    Restrict,
    Cascade,
    SetNull,
    SetDefault
}
