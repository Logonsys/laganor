namespace Laganor.Cli.Remote;

internal static class RemoteHelp
{
    public static void Group(CliOperationGroup group, CliContext context)
    {
        context.Out.WriteLine(context.Text.Format(TextKeys.GroupHelpHeader, group.Name, context.Text[group.TextKey]));
        context.Out.WriteLine();
        var actions = CliOperations.All.Where(o => o.Group == group.Name).ToList();
        var width = actions.Max(a => a.Action.Length);
        foreach (var action in actions)
        {
            context.Out.WriteLine("  " + action.Action.PadRight(width) + "  " + context.Text[action.TextKey]);
        }
    }

    public static void Command(CliOperation command, CliContext context)
    {
        var operation = OpenApiCatalog.Embedded.Find(command.OperationId)!;
        var arguments = operation.PathParameters.Select(p => "<" + CliOperations.ArgumentName(operation.Path, p.Name) + ">");
        var usage = string.Join(" ", new[] { "laganor", command.Group, command.Action }.Concat(arguments));
        context.Out.WriteLine(context.Text.Format(TextKeys.CommandHelpUsage, command.Command, context.Text[command.TextKey], usage, operation.Method.Method, operation.Path));
        if (CliOperations.SessionOnly.Contains(command.OperationId))
        {
            context.Out.WriteLine();
            context.Out.WriteLine(context.Text[TextKeys.CommandHelpSession]);
        }

        if (operation.QueryParameters.Count > 0)
        {
            context.Out.WriteLine();
            context.Out.WriteLine(context.Text[TextKeys.CommandHelpOptions]);
            var names = operation.QueryParameters.Select(p => OptionParser.OptionPrefix + ApiCommand.Kebab(p.Name) + " <" + ApiCommand.Kebab(p.Name) + ">").ToList();
            var width = names.Max(n => n.Length);
            for (var i = 0; i < names.Count; i++)
            {
                context.Out.WriteLine("  " + names[i].PadRight(width) + "  " + context.Text["Param." + operation.QueryParameters[i].Name]);
            }
        }

        if (operation.HasBody)
        {
            var fields = OpenApiCatalog.Embedded.PropertyNames(operation.BodySchema);
            context.Out.WriteLine();
            context.Out.WriteLine(context.Text.Format(TextKeys.CommandHelpBody, string.Join(", ", fields.Select(f => ApiCommand.IsSecretPath(f) ? f + " (" + context.Text[TextKeys.CommandHelpBodySecret] + ")" : f))));
        }

        context.Out.WriteLine();
        context.Out.WriteLine(context.Text[TextKeys.CommandHelpCommon]);
        context.Out.WriteLine();
        context.Out.WriteLine(context.Text[TextKeys.ExitCodes]);
    }
}
