# Fuzz regression inputs

Every input that once crashed a parser is kept here permanently, under the directory named after its fuzz target
(`<target>/<short-description>`). `Stratum.Fuzz replay` and the `Stratum.Fuzz.Tests` project run each of them on every
CI build; the expected outcome is acceptance or a typed corruption rejection. Files directly in this directory, such as
this README, are not inputs.
