using SampleApi;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddDiagnostics(builder.Configuration.GetSection("Diagnostics"));
builder.Services.AddHttpClient();
builder.Services.AddScoped<SupplierService>();

var app = builder.Build();
app.UseDiagnostics(); // first, so it times the whole pipeline

app.MapGet("/suppliers", (SupplierService suppliers) => suppliers.ListAsync());
app.MapGet("/suppliers/{id:int}", (int id, SupplierService suppliers) => suppliers.GetAsync(id));
app.MapGet("/ratings/{id:int}", async (int id) => { await Task.Delay(15); return id % 5; });

app.Run();
