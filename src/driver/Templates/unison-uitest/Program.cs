using Unison.Testing;

// Declared tests: the build lists them in the project's manifest, so a server and the Studio show them without running
// anything. Each declares its actors, so the server knows how many computers a run needs.
//
//   dotnet run --project UnisonUiTest.csproj [-- --test "name" | --tag smoke]
//   unison test UnisonUiTest.csproj --list
//   unison test UnisonUiTest.csproj --server <address or local server folder> --this --vm <pool> [--tag smoke]
//
// The first runs the tests where the program runs, from the command line or F5 in an IDE: every actor on that
// computer, with no server or host, and the apps in the background. The test explorers of Visual Studio and VS Code
// list the tests and run or debug them the same way. The suite carries the app under test (the
// project's UnisonApp). For a server run it starts or reserves the computers, copies the app to them, starts their hosts
// and runs this program with the tests chosen and each actor's computers. Each test's steps, pictures and replay go into the run's results.
return await UnisonTestApp.RunAsync(args);
