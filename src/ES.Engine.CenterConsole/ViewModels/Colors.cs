using Fe.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;

namespace ES.Engine.CenterConsole.ViewModels.Base
{
    public static class Colors
    {
        #region Members
        // Colors from argb
        public static readonly Color PALLETTE_COLOR_ONE = Color.FromArgb("#7D7A1B");
        public static readonly Color PALLETTE_COLOR_TWO = Color.FromArgb("#D7B71B");
        public static readonly Color PALLETTE_COLOR_THREE = Color.FromArgb("#B8550B");
        public static readonly Color PALLETTE_COLOR_FOUR = Color.FromArgb("#813B2C");
        public static readonly Color PALLETTE_COLOR_FIVE = Color.FromArgb("#CE8638");

        // Forrest palette
        public static readonly Color DEEP_PINE_GREEN = GetColorByName("DEEP_PINE_GREEN");
        public static readonly Color EMERALD_CANOPY = GetColorByName("EMERALD_CANOPY");
        public static readonly Color MOSSY_GREEN = GetColorByName("MOSSY_GREEN");
        public static readonly Color FERN_LEAF = GetColorByName("FERN_LEAF");
        public static readonly Color GOLDEN_BIRCH = GetColorByName("GOLDEN_BIRCH");
        public static readonly Color AUTUMN_MAPLE = GetColorByName("AUTUMN_MAPLE");
        public static readonly Color EARTHY_BARK = GetColorByName("EARTHY_BARK");
        public static readonly Color RIVER_ROCK_GRAY = GetColorByName("RIVER_ROCK_GRAY");
        public static readonly Color TWILIGHT_BLUE = GetColorByName("TWILIGHT_BLUE");
        public static readonly Color MISTY_FOG_WHITE = GetColorByName("MISTY_FOG_WHITE");

        // Ocean palette
        public static readonly Color DEPP_ABYSS_BLUE = GetColorByName("DEPP_ABYSS_BLUE");
        public static readonly Color MIDNIGHT_OCEAN = GetColorByName("MIDNIGHT_OCEAN");
        public static readonly Color TROPICAL_TEAL = GetColorByName("TROPICAL_TEAL");
        public static readonly Color SEAFOAM_GREEN = GetColorByName("SEAFOAM_GREEN");
        public static readonly Color TURQUOISE_WAVE = GetColorByName("TURQUOISE_WAVE");
        public static readonly Color CORAL_REEF = GetColorByName("CORAL_REEF");
        public static readonly Color GOLDEN_SAND = GetColorByName("GOLDEN_SAND");
        public static readonly Color SUNSET_GLOW = GetColorByName("SUNSET_GLOW");
        public static readonly Color FOAMY_WHITE = GetColorByName("FOAMY_WHITE");
        public static readonly Color STORMY_SKY_GRAY = GetColorByName("STORMY_SKY_GRAY");

        // Urban palette
        public static readonly Color ASPHALT_BLACK = GetColorByName("ASPHALT_BLACK");
        public static readonly Color CONCRETE_GRAY = GetColorByName("CONCRETE_GRAY");
        public static readonly Color STEEL_BLUE = GetColorByName("STEEL_BLUE");
        public static readonly Color GLASS_REFLECTION = GetColorByName("GLASS_REFLECTION");
        public static readonly Color NEON_CYAN = GetColorByName("NEON_CYAN");
        public static readonly Color NEON_MAGENTA = GetColorByName("NEON_MAGENTA");
        public static readonly Color STREELIGHT_AMBER = GetColorByName("STREELIGHT_AMBER");
        public static readonly Color BRICK_RED = GetColorByName("BRICK_RED");
        public static readonly Color GRAFFITI_PURLE = GetColorByName("GRAFFITI_PURLE");
        public static readonly Color FOGGY_WHITE = GetColorByName("FOGGY_WHITE");

        // Common colors
        public static readonly Color ENGINE_CLIENT_MINUS_PING = STORMY_SKY_GRAY;
        public static readonly Color POSITIVE_STATUS = TURQUOISE_WAVE;
        public static readonly Color NEGATIVE_STATUS = CORAL_REEF;
        #endregion

        #region Properties

        #endregion

        #region Methods
        public static Color GetColorByName(string colorName)
        {
            Color fromResource = null;

            try
            {
                fromResource = Application.Current.Resources[colorName] as Color;

                if (fromResource == null)
                    throw new Exception($"Resource by name {colorName} does not exist");

            }
            catch (Exception exc)
            {
                Logging.Error("Failed to get color by name", exc);
            }

            return fromResource;
        }
        #endregion
    }
}
