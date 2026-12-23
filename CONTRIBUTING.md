# Contributing

Issues and pull requests are welcome. This package is developed for one game first, so changes that serve that game come first, and replies may take a while.

## Pull requests

- Keep each pull request to one change.
- Use the words in the [glossary](GLOSSARY.md). When your change brings a new term, add its row in the same pull request.
- Run the core tests: `dotnet test dotnet/Core.Tests/FrameVideo.Core.Tests.csproj`.
- Code that doesn't need Unity goes under `Assets/Runtime/Core/`, with its tests under `Assets/Tests/Core/`, so the tests run without Unity.

## AI-assisted contributions

AI-assisted pull requests are welcome when you say so in the pull request and you have tested the change yourself. Add an `Assisted-by:` or `Co-Authored-By:` trailer to commits where an AI tool wrote a meaningful part. Every change gets a human review before it's merged.

Please don't add AI-generated images, video or audio to the repository, samples included.
