using McTools.Xrm.Connection;
using Microsoft.Xrm.Sdk;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace XrmToolBox.Cli.Infrastructure
{
    public static class DataverseValueFormatter
    {
        public static object ToJsonValue(object rawValue)
        {
            if (rawValue == null) return null;

            switch (rawValue)
            {
                case AliasedValue aliased:
                    return ToJsonValue(aliased.Value);
                case EntityReference er:
                    return new
                    {
                        Id = er.Id,
                        LogicalName = er.LogicalName,
                        Name = er.Name
                    };
                case OptionSetValue osv:
                    return osv.Value;
                case OptionSetValueCollection osvc:
                    return osvc.Select(o => o.Value).ToArray();
                case Money money:
                    return money.Value;
                case BooleanManagedProperty bmp:
                    return bmp.Value;
                case byte[] bytes:
                    return Convert.ToBase64String(bytes);
                default:
                    return rawValue;
            }
        }

        public static string ToDisplayString(Entity entity, string attributeName)
        {
            if (entity == null) return string.Empty;

            if (entity.FormattedValues != null &&
                entity.FormattedValues.TryGetValue(attributeName, out var formatted) &&
                !string.IsNullOrEmpty(formatted))
            {
                return formatted;
            }

            if (!entity.Attributes.TryGetValue(attributeName, out var rawValue) || rawValue == null)
            {
                return string.Empty;
            }

            return FormatRawValue(rawValue);
        }

        public static string FormatRawValue(object rawValue)
        {
            if (rawValue == null) return string.Empty;

            switch (rawValue)
            {
                case AliasedValue aliased:
                    return FormatRawValue(aliased.Value);
                case EntityReference er:
                    return !string.IsNullOrEmpty(er.Name) ? $"{er.Name} ({er.LogicalName}:{er.Id})" : $"{er.LogicalName}:{er.Id}";
                case OptionSetValue osv:
                    return osv.Value.ToString(CultureInfo.InvariantCulture);
                case OptionSetValueCollection osvc:
                    return string.Join(", ", osvc.Select(o => o.Value.ToString(CultureInfo.InvariantCulture)));
                case Money money:
                    return money.Value.ToString(CultureInfo.InvariantCulture);
                case BooleanManagedProperty bmp:
                    return bmp.Value.ToString();
                case DateTime dt:
                    return dt.ToString("O", CultureInfo.InvariantCulture);
                case byte[] bytes:
                    return $"<{bytes.Length} bytes>";
                default:
                    return Convert.ToString(rawValue, CultureInfo.InvariantCulture) ?? string.Empty;
            }
        }

        public static Dictionary<string, object> EntityToJsonDictionary(Entity entity)
        {
            var dict = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = entity.Id,
                ["LogicalName"] = entity.LogicalName
            };

            foreach (var attr in entity.Attributes.OrderBy(a => a.Key, StringComparer.OrdinalIgnoreCase))
            {
                dict[attr.Key] = ToJsonValue(attr.Value);
                if (entity.FormattedValues != null && entity.FormattedValues.TryGetValue(attr.Key, out var formatted))
                {
                    dict[attr.Key + "@FormattedValue"] = formatted;
                }
            }

            return dict;
        }
    }
}
