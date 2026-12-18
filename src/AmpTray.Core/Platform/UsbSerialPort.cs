namespace AmpTray.Platform;

/// <summary>A USB serial port and the USB serial number (iSerial) of the device behind it; "" when the device reports none.</summary>
public sealed record UsbSerialPort(string Port, string Serial);
