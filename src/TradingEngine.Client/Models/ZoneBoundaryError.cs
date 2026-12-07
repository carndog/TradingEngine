namespace TradingEngine.Client.Models;

public sealed record ZoneBoundaryError(
    ZoneEditModel Zone,
    string ZoneLabel,
    string FirstField,
    string SecondField,
    string Comparison)
{
    public string MessageId => $"{Zone.FieldId(FirstField)}-error";

    public bool Includes(string field) => field == FirstField || field == SecondField;
}
