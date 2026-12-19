using System.ComponentModel.DataAnnotations;
using System.Reflection;
using TaskManagement.Api.Contracts;

namespace TaskManagement.Tests;

/// <summary>
/// Tests for the API contracts: they verify that the validation attributes
/// are actually present on the constructor parameters. This is critical because
/// ASP.NET Core validates models by attributes on primary/positional-constructor
/// parameters, not on properties (record properties do not inherit them).
/// </summary>
public sealed class ContractValidationTests
{
    /// <summary>Returns the attributes declared on a constructor parameter of the record's property.</summary>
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

        // Description is optional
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

        // Partial update: no single field is mandatory
        Assert.Null(required);
    }

    [Fact]
    public void UpdateRequest_Status_IsNullable_AllowingPartialUpdate()
    {
        var property = typeof(UpdateTaskRequest).GetProperty(nameof(UpdateTaskRequest.Status))!;
        var ctorParam = typeof(UpdateTaskRequest).GetConstructors().Single()
            .GetParameters().Single(p => p.Name == nameof(UpdateTaskRequest.Status));

        // Status must be nullable so that null means "do not change"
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