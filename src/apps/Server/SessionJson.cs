using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Unison.Server;

/// <summary>The computers <c>prepare</c> made ready, as its session file lists them: names as written in C#.</summary>
[JsonSerializable(typeof(List<PreparedComputer>))]
internal sealed partial class SessionJson : JsonSerializerContext;
