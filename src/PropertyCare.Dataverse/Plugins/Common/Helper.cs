using System;
using Microsoft.Xrm.Sdk;

namespace Plugins.Common
{
    public static class Helper
    {
        private static readonly TimeZoneInfo EgyptTimeZone =
            TimeZoneInfo.FindSystemTimeZoneById("Egypt Standard Time");

        public static T Merge<T>(Entity target, Entity preImage) where T : Entity, new()
        {
            var result = new T();

            if (preImage != null)
            {
                result.Id = preImage.Id;
                foreach (var attr in preImage.Attributes)
                    result[attr.Key] = attr.Value;
            }

            if (target.Id != Guid.Empty)
                result.Id = target.Id;

            foreach (var attr in target.Attributes)
                result[attr.Key] = attr.Value;

            return result;
        }

        public static bool Same(EntityReference first, EntityReference second)
        {
            if (first == null || second == null)
                return first == null && second == null;

            return first.Id == second.Id &&
                   string.Equals(first.LogicalName, second.LogicalName, StringComparison.OrdinalIgnoreCase);
        }

        public static DateTime AsUtc(DateTime value)
        {
            if (value.Kind == DateTimeKind.Utc)
                return value;

            return value.Kind == DateTimeKind.Local
                ? value.ToUniversalTime()
                : DateTime.SpecifyKind(value, DateTimeKind.Utc);
        }

        public static DateTime EgyptDate(DateTime value) =>
            TimeZoneInfo.ConvertTimeFromUtc(AsUtc(value), EgyptTimeZone).Date;

        public static void Fail(string message) =>
            throw new InvalidPluginExecutionException(message);
    }
}
