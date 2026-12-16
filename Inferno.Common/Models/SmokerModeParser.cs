namespace Inferno.Common.Models
{
    /// <summary>
    /// The one way to turn text (an API body, an MQTT payload) into a
    /// <see cref="SmokerMode"/>. Only the mode's name is accepted, any case.
    /// Enum.Parse alone also takes numbers ("99", "-1") and hands back values no mode
    /// handles, which once latched the auger on; those are refused here.
    /// </summary>
    public static class SmokerModeParser
    {
        public static bool TryParse(string? text, out SmokerMode mode)
        {
            mode = default;
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            string trimmed = text.Trim();
            foreach (var name in Enum.GetNames<SmokerMode>())
            {
                if (string.Equals(name, trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    mode = Enum.Parse<SmokerMode>(name);
                    return true;
                }
            }
            return false;
        }
    }
}
