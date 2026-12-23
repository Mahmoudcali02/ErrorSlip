using ErrorSlip;

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
Console.OutputEncoding = System.Text.Encoding.UTF8;

var app = new App
{
    Out = Console.Out,
    Err = Console.Error,
    Env = Environment.GetEnvironmentVariable,
    Cwd = Directory.GetCurrentDirectory(),
};
return await app.RunAsync(args, cts.Token);
