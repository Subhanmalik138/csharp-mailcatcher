using MailCatcher.Core;
using MailCatcher.Server;

// Standalone mode: `dotnet run --project src/MailCatcher.Server` serves the
// inbox on http://127.0.0.1:1080 with the store in ./maildata.
// The CLI (`mailcatcher serve`) is the normal entry point — it runs the SMTP
// server and this inbox together.
var store = new MailStore(args.Length > 0 ? args[0] : "maildata");
var app = MailCatcherApp.Create(store, 1080);
Console.WriteLine("MailCatcher inbox: http://127.0.0.1:1080");
app.Run();
return 0;
