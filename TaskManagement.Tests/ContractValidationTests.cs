using System.ComponentModel.DataAnnotations;
using System.Reflection;
using TaskManagement.Api.Contracts;

namespace TaskManagement.Tests;

/// <summary>
/// РўРµСЃС‚С‹ РєРѕРЅС‚СЂР°РєС‚РѕРІ API: С„РёРєСЃРёСЂСѓСЋС‚, С‡С‚Рѕ РІР°Р»РёРґР°С†РёРѕРЅРЅС‹Рµ Р°С‚СЂРёР±СѓС‚С‹ РґРµР№СЃС‚РІРёС‚РµР»СЊРЅРѕ
/// РїСЂРёСЃСѓС‚СЃС‚РІСѓСЋС‚ РЅР° РїР°СЂР°РјРµС‚СЂР°С… РєРѕРЅСЃС‚СЂСѓРєС‚РѕСЂР°. Р­С‚Рѕ РєСЂРёС‚РёС‡РЅРѕ, РїРѕС‚РѕРјСѓ С‡С‚Рѕ ASP.NET Core
/// РІР°Р»РёРґРёСЂСѓРµС‚ РјРѕРґРµР»СЊ РїРѕ Р°С‚СЂРёР±СѓС‚Р°Рј РЅР° РїР°СЂР°РјРµС‚СЂР°С… primary/positional-РєРѕРЅСЃС‚СЂСѓРєС‚РѕСЂР°,
/// Р° РЅРµ РЅР° СЃРІРѕР№СЃС‚РІР°С… (СЃРІРѕР№СЃС‚РІР° record РёС… РЅРµ РЅР°СЃР»РµРґСѓСЋС‚).
/// </summary>
public sealed class ContractValidationTests
{
    /// <summary>Р’РѕР·РІСЂР°С‰Р°РµС‚ Р°С‚СЂРёР±СѓС‚С‹, РѕР±СЉСЏРІР»РµРЅРЅС‹Рµ РЅР° РїР°СЂР°РјРµС‚СЂРµ РєРѕРЅСЃС‚СЂСѓРєС‚РѕСЂР° СЃРІРѕР№СЃС‚РІР°.</summary>
    private static Attribute[] GetCtorParamAttributes(Type type, string propertyName)
    {
        var ctor = type.GetConstructors().Single(c =>
            c.GetParameters().Any(p => p.Name == propertyName));

        return ctor.GetParameters()
            .Single(p => p.Name == propertyName)
            .GetCustomAttributes(inherit: true)
            .Cast<Attribute>()
            .ToArray();
    }

    private static T? GetAttribute<T>(Type type, string propertyName) where T : Attribute =>
        GetCtorParamAttributes(type, propertyName).OfType<T>().FirstOrDefault();

    [Fact]
    public void CreateRequest_Title_HasRequiredAttribute()
    {
        var attr = GetAttribute<RequiredAttribute>(typeof(CreateTaskRequest), nameof(CreateTaskRequest.Title));

        Assert.NotNull(attr);
    }

    [Fact]
    public void CreateRequest_Title_HasStringLength200()
    {
        var attr = GetAttribute<StringLengthAttribute>(typeof(CreateTaskRequest), nameof(CreateTaskRequest.Title));

        Assert.NotNull(attr);
        Assert.Equal(200, attr!.MaximumLength);
        Assert.Equal(1, attr.MinimumLength);
    }

    [Fact]
    public void CreateRequest_Description_HasStringLength2000_NoRequired()
    {
        var length = GetAttribute<StringLengthAttribute>(
            typeof(CreateTaskRequest), nameof(CreateTaskRequest.Description));
        var required = GetAttribute<RequiredAttribute>(
            typeof(CreateTaskRequest), nameof(CreateTaskRequest.Description));

        Assert.NotNull(length);
        Assert.Equal(2000, length!.MaximumLength);

        // Description РѕРїС†РёРѕРЅР°Р»РµРЅ
        Assert.Null(required);
    }

    [Fact]
    public void UpdateRequest_Title_HasStringLength200()
    {
        var attr = GetAttribute<StringLengthAttribute>(typeof(UpdateTaskRequest), nameof(UpdateTaskRequest.Title));

        Assert.NotNull(attr);
        Assert.Equal(200, attr!.MaximumLength);
    }

    [Fact]
    public void UpdateRequest_Description_HasStringLength2000_NoRequired()
    {
        var length = GetAttribute<StringLengthAttribute>(
            typeof(UpdateTaskRequest), nameof(UpdateTaskRequest.Description));
        var required = GetAttribute<RequiredAttribute>(
            typeof(UpdateTaskRequest), nameof(UpdateTaskRequest.Description));

        Assert.NotNull(length);
        Assert.Equal(2000, length!.MaximumLength);

        // С‡Р°СЃС‚РёС‡РЅРѕРµ РѕР±РЅРѕРІР»РµРЅРёРµ: РЅРё РѕРґРЅРѕ РїРѕР»Рµ РЅРµ РѕР±СЏР·Р°С‚РµР»СЊРµРЅРѕ
        Assert.Null(required);
    }

    [Fact]
    public void UpdateRequest_Status_IsNullable_AllowingPartialUpdate()
    {
        var property = typeof(UpdateTaskRequest).GetProperty(nameof(UpdateTaskRequest.Status))!;
        var ctorParam = typeof(UpdateTaskRequest).GetConstructors().Single()
            .GetParameters().Single(p => p.Name == nameof(UpdateTaskRequest.Status));

        // Status РґРѕР»Р¶РµРЅ Р±С‹С‚СЊ nullable, С‡С‚РѕР±С‹ null РѕР·РЅР°С‡Р°Р» "РЅРµ РјРµРЅСЏС‚СЊ"
        Assert.True(Nullable.GetUnderlyingType(property.PropertyType) == typeof(Domain.UserTaskStatus));
        Assert.True(ctorParam.ParameterType == typeof(Domain.UserTaskStatus?));
    }

    [Fact]
    public void TaskResponse_MapsDomainEntity_FieldsMatch()
    {
        var task = new Domain.TaskItem
        {
            Id = Guid.NewGuid(),
            Title = "Buy milk",
            Description = "Tomorrow",
            Status = Domain.UserTaskStatus.InProgress,
            CreatedAt = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            UpdatedAt = new DateTime(2024, 1, 2, 0, 0, 0, DateTimeKind.Utc)
        };

        var response = TaskResponse.From(task);

        Assert.Equal(task.Id, response.Id);
        Assert.Equal(task.Title, response.Title);
        Assert.Equal(task.Description, response.Description);
        Assert.Equal(task.Status, response.Status);
        Assert.Equal(task.CreatedAt, response.CreatedAt);
        Assert.Equal(task.UpdatedAt, response.UpdatedAt);
    }

    [Fact]
    public void TaskResponse_WithNullDescription_MapsNull()
    {
        var task = new Domain.TaskItem { Id = Guid.NewGuid(), Title = "T" };

        var response = TaskResponse.From(task);

        Assert.Null(response.Description);
    }
}
