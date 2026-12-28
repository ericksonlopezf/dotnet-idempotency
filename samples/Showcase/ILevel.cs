// Copyright © Erickson Lopez. MIT License.
using System.Threading.Tasks;

namespace EricksonLopez.Idempotency.Showcase;

public interface ILevel
{
    int LevelNumber => 0;

    string Name { get; }

    string Title => Name;

    string Description { get; }

    Task ExecuteAsync();

    Task RunAsync() => ExecuteAsync();
}
