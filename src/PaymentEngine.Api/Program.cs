using PaymentEngine.Api;
using PaymentEngine.Api.Endpoints;
using PaymentEngine.Api.Exceptions;
using PaymentEngine.Api.Idempotency;
using PaymentEngine.Application;
using PaymentEngine.Infrastructure;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.

builder.Services.AddApplication();
builder.Services.AddInfrastructure(builder.Configuration);
builder.Services.AddIdempotency(builder.Configuration);
builder.Services.AddApiIdempotency();
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
builder.Services.AddAuthorization();
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    await app.Services.MigrateDatabaseAsync();
}

if (app.Environment.IsDevelopment())
{
    await app.Services.SeedDevelopmentDataAsync();
}

// Configure the HTTP request pipeline.
app.UseMiddleware<IdempotencyMiddleware>();
app.UseExceptionHandler();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseHttpsRedirection();

app.UseAuthorization();

app.MapTransferEndpoints();

app.Run();

public partial class Program;
