using System.Text.Json;
using System.Text.Json.Serialization;

namespace TheLibrary.Server.Infrastructure;

// Every timestamp the server stores is UTC (DateTime.UtcNow), but EF Core and
// Hangfire hand them back with Kind=Unspecified, which System.Text.Json writes
// WITHOUT a 'Z'. Browsers parse an offset-less ISO date-time as LOCAL time, so
// every "at"/"lastSyncedAt" in the UI was an hour out during BST. Writing
// Unspecified values as UTC makes the offset explicit. Reads are unchanged.
public sealed class UtcDateTimeJsonConverter : JsonConverter<DateTime>
{
    public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => reader.GetDateTime();

    public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options)
        => writer.WriteStringValue(value.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(value, DateTimeKind.Utc)
            : value);
}
