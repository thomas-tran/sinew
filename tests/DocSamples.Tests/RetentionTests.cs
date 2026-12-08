using System;
using DocSamples.Retention;
using Sinew.Messaging;

namespace DocSamples.Tests;

public class RetentionTests
{
    [Fact]
    public void The_production_settings_keep_the_inbox_window_above_the_minimum()
    {
        var options = RetentionSetup.Production();

        Assert.True(options.Inbox >= RetentionOptions.MinimumInboxWindow);
        Assert.Equal(TimeSpan.FromDays(21), options.Inbox);
    }
}
