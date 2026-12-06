using Microsoft.Extensions.Logging;

namespace Dispatch.Host.Freight;

internal static partial class FreightLog
{
    [LoggerMessage(Level = LogLevel.Information,
        Message = "Holding a bay for shipment {Shipment} on carrier {Carrier} for {DwellSeconds}s.")]
    internal static partial void HoldingBay(this ILogger logger, string shipment, string carrier, double dwellSeconds);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Shipment {Shipment} was cleared before it was lodged; the run walks on without parking.")]
    internal static partial void ShipmentClearedBeforeLodged(this ILogger logger, string shipment);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Shipment {Shipment} waits for customs; the run parks and the desk will say when to look.")]
    internal static partial void ShipmentWaitsForCustoms(this ILogger logger, string shipment);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Holding shipment {Shipment} until {ReleaseAt:O}; the run parks and the bay is free.")]
    internal static partial void HoldingShipmentUntil(this ILogger logger, string shipment, DateTimeOffset releaseAt);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Printing the label for shipment {Shipment}; the bay is held for {DwellSeconds}s.")]
    internal static partial void PrintingLabel(this ILogger logger, string shipment, double dwellSeconds);
}
