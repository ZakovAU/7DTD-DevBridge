using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEngine;

namespace SevenDaysDevReload
{
	/// <summary>Text for any object. Only reads fields, because properties can have side effects</summary>
	internal static class Describer
	{
		const int MaxLength = 20000, MaxItems = 50;

		public static string Describe(object value, int depth = 2)
		{
			var text = new StringBuilder();
			Write(text, value, depth, "");
			return text.Length > MaxLength ? text.ToString(0, MaxLength) + "\n... (cut)" : text.ToString();
		}

		static string Simple(object value)
		{
			switch (value)
			{
				case null: return "null";
				case string text: return '"' + text + '"';
				case IFormattable formattable when value.GetType().IsPrimitive || value is Enum || value is decimal || value is DateTime || value is TimeSpan
					|| value.GetType().Namespace == "UnityEngine" && value.GetType().IsValueType:
					return formattable.ToString(null, System.Globalization.CultureInfo.InvariantCulture);
				case bool _: case char _: case Type _: case MemberInfo _: case Delegate _: case Vector3i _: case Vector2i _: return value.ToString();
				default: return null;
			}
		}

		static string Name(object value)
		{
			string text;
			try { text = value.ToString(); }
			catch (Exception ex) { text = ex.GetType().Name; }
			var type = value.GetType();
			return text == type.ToString() ? type.Name : $"{type.Name} ({text})";
		}

		static void Write(StringBuilder text, object value, int depth, string indent)
		{
			if (text.Length > MaxLength) return;
			var simple = Simple(value);
			if (simple != null)
			{
				_ = text.Append(simple);
				return;
			}
			_ = text.Append(Name(value));
			if (depth <= 0 || value is UnityEngine.Object unityObject && !unityObject) return;
			indent += "  ";
			if (value is IDictionary dictionary)
			{
				_ = text.Append($" with {dictionary.Count} entries");
				var count = 0;
				foreach (DictionaryEntry entry in dictionary)
				{
					if (count++ == MaxItems) break;
					_ = text.Append('\n').Append(indent);
					Write(text, entry.Key, 0, indent);
					_ = text.Append(": ");
					Write(text, entry.Value, depth - 1, indent);
				}
				return;
			}
			if (value is IEnumerable items && !(value is Transform))
			{
				if (value is ICollection collection) _ = text.Append($" with {collection.Count} items");
				var count = 0;
				foreach (var item in items)
				{
					if (count++ == MaxItems)
					{
						_ = text.Append('\n').Append(indent).Append("...");
						break;
					}
					_ = text.Append('\n').Append(indent).Append("- ");
					Write(text, item, depth - 1, indent);
				}
				return;
			}
			for (var type = value.GetType(); type != null && type != typeof(object) && type.Namespace != "UnityEngine"; type = type.BaseType)
				foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Where(field => field.Name[0] != '<' || field.Name.EndsWith("k__BackingField")))
				{
					_ = text.Append('\n').Append(indent).Append(field.Name.Replace("<", "").Replace(">k__BackingField", "")).Append(" = ");
					Write(text, field.GetValue(value), depth - 1, indent);
				}
		}
	}
}
