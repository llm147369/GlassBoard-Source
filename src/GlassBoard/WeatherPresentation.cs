using System.Text.RegularExpressions;

namespace GlassBoard;

public static class WeatherPresentation
{
	public static string Place(string requested, GeoPlace resolved)
	{
		if (!string.IsNullOrWhiteSpace(requested) && !WeatherClient.Coordinates(requested, out var _))
		{
			return WeatherClient.NormalizeCity(requested);
		}
		if (resolved != null)
		{
			return resolved.Name;
		}
		return "Î´ÖªµØµã";
	}

	public static string Description(int code, string description)
	{
		string text = (description ?? "").Trim();
		if (Regex.IsMatch(text, "[\\u3400-\\u9fff]"))
		{
			return text;
		}
		string text2 = text.ToLowerInvariant();
		if (text2.Contains("thunder"))
		{
			return "À×Óê";
		}
		if (text2.Contains("blizzard"))
		{
			return "±©·çÑ©";
		}
		if (text2.Contains("sleet"))
		{
			return "Óê¼ĞÑ©";
		}
		if (text2.Contains("snow"))
		{
			if (!text2.Contains("heavy"))
			{
				if (!text2.Contains("light"))
				{
					return "Ñ©";
				}
				return "Ğ¡Ñ©";
			}
			return "´óÑ©";
		}
		if (text2.Contains("freezing") && (text2.Contains("rain") || text2.Contains("drizzle")))
		{
			return "¶³Óê";
		}
		if (text2.Contains("rain") || text2.Contains("drizzle"))
		{
			if (!text2.Contains("heavy") && !text2.Contains("torrential"))
			{
				if (!text2.Contains("moderate"))
				{
					if (!text2.Contains("light") && !text2.Contains("drizzle"))
					{
						if (!text2.Contains("shower"))
						{
							return "Óê";
						}
						return "ÕóÓê";
					}
					return "Ğ¡Óê";
				}
				return "ÖĞÓê";
			}
			return "´óÓê";
		}
		if (text2.Contains("fog") || text2.Contains("mist"))
		{
			return "Îí";
		}
		if (text2.Contains("overcast"))
		{
			return "Òõ";
		}
		if (text2.Contains("cloud"))
		{
			return "¶àÔÆ";
		}
		if (text2.Contains("sunny"))
		{
			return "Çç";
		}
		if (text2.Contains("clear"))
		{
			return "Çç";
		}
		if (text2.Contains("ice") || text2.Contains("hail"))
		{
			return "±ùÁ£";
		}
		return WmoDescription(code);
	}

	private static string WmoDescription(int code)
	{
		switch (code)
		{
		case 0:
			return "Çç";
		case 1:
			return "Çç¼ä¶àÔÆ";
		case 2:
			return "¶àÔÆ";
		case 3:
			return "Òõ";
		case 45:
		case 48:
			return "Îí";
		case 51:
		case 53:
		case 55:
			return "Ã«Ã«Óê";
		case 56:
		case 57:
		case 66:
		case 67:
			return "¶³Óê";
		case 61:
			return "Ğ¡Óê";
		case 63:
			return "ÖĞÓê";
		case 65:
			return "´óÓê";
		case 71:
			return "Ğ¡Ñ©";
		case 73:
			return "ÖĞÑ©";
		case 75:
			return "´óÑ©";
		case 77:
			return "Ñ©Á£";
		case 80:
		case 81:
		case 82:
			return "ÕóÓê";
		default:
			switch (code)
			{
			case 85:
			case 86:
				return "ÕóÑ©";
			case 95:
			case 96:
			case 99:
				return "À×Óê";
			default:
				return "ÌìÆøÔİÎ´Öª";
			}
		}
	}

	public static string Icon(int code, string description)
	{
		string text = Description(code, description);
		if (text.Contains("À×"))
		{
			return "storm";
		}
		if (text.Contains("Ñ©") || text.Contains("±ù"))
		{
			return "snow";
		}
		if (text.Contains("Óê"))
		{
			return "rain";
		}
		if (text.Contains("Îí"))
		{
			return "fog";
		}
		if (text.Contains("ÔÆ") || text.Contains("Òõ"))
		{
			return "cloud";
		}
		if (text == "Çç")
		{
			return "sun";
		}
		return "cloud";
	}
}
