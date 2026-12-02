namespace WinNutNg.Nut;

/// <summary>A UPS as listed by <c>LIST UPS</c>.</summary>
public sealed record UpsDevice(string Name, string Description);

/// <summary>A UPS command as listed by <c>LIST CMD</c>.</summary>
public sealed record UpsCommand(string Name);
