using Unison.Testing;

// Unison Studio's own UI tests. Each Studio they start keeps its settings, the servers it knows and its local server
// in a folder of its own (UNISON_HOME), so a person's Studio, host and server on the same computer are left
// alone; the apps run in the background and are driven through their automation endpoints.
//
//   dotnet run --project tests/Unison.Studio.UiTests
//   dotnet run --project tests/Unison.Studio.UiTests -- --test "S04.*"
//   dotnet test tests/Unison.Studio.UiTests
return await UnisonTestApp.RunAsync(args);
