using System;
using System.Globalization;
using System.Numerics;

using ACE.Entity;
using ACE.Server.MlTreasure;
using ACE.Server.WorldObjects;

namespace ACE.Server.Pins
{
    /// <summary>Chat text for pins (/pin list). Pure: reads the record and the viewer's Position, and calls Player.PinDistance (a static helper) for the distance.</summary>
    public static class PinText
    {
        /// <summary>
        /// "Pin 2 (Hub): 1.4 km NE", "Pin 3 (Ruins): inside Mite Maze", "Pin 4 (Camp): in another realm". The distance is the
        /// true 3D distance in metres (Player.PinDistance, the same figure the arrival check uses), rounded to a whole metre
        /// before the km switch: under 1000 m as whole metres, else one decimal of km. The bearing is horizontal only. A pin
        /// within 1 m horizontally reads "N m above"/"N m below" by its rounded height difference, or "here" when that is 0. A hidden pin gets " (hidden)".
        /// </summary>
        public static string Describe(int slot, PinRecord pin, Position viewer)
        {
            var head = string.IsNullOrEmpty(pin.Label) ? $"Pin {slot}" : $"Pin {slot} ({pin.Label})";

            return $"{head}: {Where(pin, viewer)}{(pin.Hidden ? " (hidden)" : "")}";
        }

        /// <summary>
        /// The confirmation line the /pin command sends after a successful request (the web client has its own feedback, so
        /// RequestPin itself stays quiet): "Pin 1 (Hub) set: here.", "Pin 2 set: 1.4 km NE.", "Pin 3 cleared.", "Pin 3 hidden.",
        /// "Pin 3 shown.", "Pin 3 renamed to 'Camp'.", "Cleared 2 pins." (<see cref="PinResult.Count"/> for ClearAllPlayer). <paramref name="pin"/> is the pin as stored after the request, null for a clear. Null for a failed result.
        /// </summary>
        public static string Confirm(PinOp op, PinResult result, PinRecord pin, Position viewer)
        {
            if (!result.Ok)
                return null;

            switch (op)
            {
                case PinOp.SetHere:
                case PinOp.SetTarget:
                case PinOp.SetMap:
                    if (pin == null)
                        return null;
                    return string.IsNullOrEmpty(pin.Label)
                        ? $"Pin {result.Slot} set: {Where(pin, viewer)}."
                        : $"Pin {result.Slot} ({pin.Label}) set: {Where(pin, viewer)}.";

                case PinOp.Clear:
                    return $"Pin {result.Slot} cleared.";

                case PinOp.Hide:
                    return $"Pin {result.Slot} hidden.";

                case PinOp.Unhide:
                    return $"Pin {result.Slot} shown.";

                case PinOp.Rename:
                    return $"Pin {result.Slot} renamed to '{pin?.Label ?? ""}'.";

                case PinOp.ClearAllPlayer:
                    return result.Count == 1 ? "Cleared 1 pin." : $"Cleared {result.Count} pins.";

                default:
                    return null;
            }
        }

        private static string Where(PinRecord pin, Position viewer)
        {
            if (viewer == null)
                return "location unknown";

            if (pin.RealmId != viewer.RealmID)
                return "in another realm";

            if (IsIndoor(pin.CellId))
                return string.IsNullOrEmpty(pin.Place) ? $"indoors (0x{pin.CellId >> 16:X4})" : $"inside {pin.Place}";

            if (IsIndoor(viewer.Cell))
                return "outside";

            var d = Player.PinDistance(pin, viewer.Cell, viewer.PositionX, viewer.PositionY, viewer.PositionZ, viewer.RealmID);

            if (d == null)
                return "outside";

            var metres = (int)Math.Round(d.Value);
            var distance = metres < 1000
                ? $"{metres} m"
                : $"{(metres / 1000f).ToString("0.0", CultureInfo.InvariantCulture)} km";

            var from = MapCoords(viewer.Cell, viewer.PositionX, viewer.PositionY);
            var to = MapCoords(pin.CellId, pin.X, pin.Y);

            if (MlTreasureGeometry.DistanceMetres(from, to) < 1f)
            {
                var dz = pin.Z - viewer.PositionZ;
                var dzMetres = (int)Math.Round(Math.Abs(dz));

                return dzMetres == 0 ? "here" : $"{dzMetres} m {(dz > 0 ? "above" : "below")}";
            }

            return $"{distance} {Abbreviate(MlTreasureGeometry.Bearing8(from, to))}";
        }

        private static bool IsIndoor(uint cell) => (cell & 0xFFFF) >= 0x100;

        /// <summary>Map coordinates of an outdoor point, the same maths as PositionExtensions.GetMapCoords (192 m landblocks, 240 m per map unit).</summary>
        private static Vector2 MapCoords(uint cell, float x, float y)
        {
            var gx = (int)(cell >> 24) * 192f + x;
            var gy = (int)((cell >> 16) & 0xFF) * 192f + y;

            return new Vector2(gx / 240f - 102f, gy / 240f - 102f);
        }

        private static string Abbreviate(string bearing)
        {
            switch (bearing)
            {
                case "north": return "N";
                case "northeast": return "NE";
                case "east": return "E";
                case "southeast": return "SE";
                case "south": return "S";
                case "southwest": return "SW";
                case "west": return "W";
                default: return "NW";
            }
        }
    }
}
