namespace EntityWarden.Enums;

public enum DbReferentialAction : byte
{
    NoAction,
    Restrict,
    Cascade,
    SetNull,
    SetDefault
}
