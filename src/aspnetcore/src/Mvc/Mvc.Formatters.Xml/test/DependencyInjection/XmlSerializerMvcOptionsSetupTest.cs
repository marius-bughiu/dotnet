// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.ComponentModel.DataAnnotations;
using System.Xml;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Formatters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ModelBinding.Validation;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.Extensions.DependencyInjection;

public class XmlSerializerMvcOptionsSetupTest
{
    [Theory]
    [InlineData("System.Xml.Linq.XObject")]
    [InlineData("System.Xml.XmlNode")]
    public void SuppressesChildValidationForXmlNodeTypes(string typeName)
    {
        var options = new MvcOptions();
        new XmlSerializerMvcOptionsSetup(NullLoggerFactory.Instance).Configure(options);

        Assert.Contains(options.ModelMetadataDetailsProviders,
            provider => provider is Microsoft.AspNetCore.Mvc.ModelBinding.SuppressChildValidationMetadataProvider suppression &&
                suppression.FullTypeName == typeName);
    }

    [Fact]
    public void XmlSerializerValidationSkipsChildrenOfConcreteXmlNodesAndReportsOtherErrors()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMvcCore().AddDataAnnotations().AddXmlSerializerFormatters();
        using var provider = services.BuildServiceProvider();
        var metadata = provider.GetRequiredService<IModelMetadataProvider>();
        Assert.False(metadata.GetMetadataForType(typeof(XElement)).ValidateChildren);
        Assert.False(metadata.GetMetadataForType(typeof(XmlElement)).ValidateChildren);

        var model = new XmlValidationModel
        {
            LinqNode = new XElement("item", "text"),
            DomNode = new XmlDocument().CreateElement("item"),
        };
        model.DomNode.InnerText = "text";
        var context = new ActionContext { HttpContext = new DefaultHttpContext { RequestServices = provider } };
        context.ModelState.SetModelValue("payload.LinqNode.Value", "text", "text");
        context.ModelState.SetModelValue("payload.DomNode.InnerText", "text", "text");

        provider.GetRequiredService<IObjectModelValidator>().Validate(context, null, "payload", model);

        Assert.Equal(ModelValidationState.Skipped, context.ModelState.GetValidationState("payload.LinqNode.Value"));
        Assert.Equal(ModelValidationState.Skipped, context.ModelState.GetValidationState("payload.DomNode.InnerText"));
        Assert.Equal(1, context.ModelState.ErrorCount);
        Assert.Equal("Enter a label.", Assert.Single(context.ModelState["payload.Label"].Errors).ErrorMessage);
    }

    private sealed class XmlValidationModel
    {
        [Required]
        public XElement LinqNode { get; set; }

        [Required]
        public XmlElement DomNode { get; set; }

        [Required(ErrorMessage = "Enter a label.")]
        public string Label { get; set; }
    }

    [Fact]
    public void AddsFormatterMapping()
    {
        // Arrange
        var optionsSetup = new XmlSerializerMvcOptionsSetup(NullLoggerFactory.Instance);
        var options = new MvcOptions();

        // Act
        optionsSetup.Configure(options);

        // Assert
        var mappedContentType = options.FormatterMappings.GetMediaTypeMappingForFormat("xml");
        Assert.Equal("application/xml", mappedContentType);
    }

    [Fact]
    public void DoesNotOverrideExistingMapping()
    {
        // Arrange
        var optionsSetup = new XmlSerializerMvcOptionsSetup(NullLoggerFactory.Instance);
        var options = new MvcOptions();
        options.FormatterMappings.SetMediaTypeMappingForFormat("xml", "text/xml");

        // Act
        optionsSetup.Configure(options);

        // Assert
        var mappedContentType = options.FormatterMappings.GetMediaTypeMappingForFormat("xml");
        Assert.Equal("text/xml", mappedContentType);
    }

    [Fact]
    public void AddsInputFormatter()
    {
        // Arrange
        var optionsSetup = new XmlSerializerMvcOptionsSetup(NullLoggerFactory.Instance);
        var options = new MvcOptions();

        // Act
        optionsSetup.Configure(options);

        // Assert
        Assert.IsType<XmlSerializerInputFormatter>(Assert.Single(options.InputFormatters));
    }

    [Fact]
    public void AddsOutputFormatter()
    {
        // Arrange
        var optionsSetup = new XmlSerializerMvcOptionsSetup(NullLoggerFactory.Instance);
        var options = new MvcOptions();

        // Act
        optionsSetup.Configure(options);

        // Assert
        Assert.IsType<XmlSerializerOutputFormatter>(Assert.Single(options.OutputFormatters));
    }
}
