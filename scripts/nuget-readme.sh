#!/usr/bin/env bash
# ---------------------------------------------------------------------------------------------------------------------
# File:        nuget-readme.sh
# Project:     Plugin.Maui.BackgroundTransfer
# Created:     2026-12-26
# Author:      Michele Nucci
#
# Copyright (c) 2026 Michele Nucci
# SPDX-License-Identifier: Apache-2.0
#
# Licensed under the Apache License, Version 2.0 (the "License"); you may not use this file except in compliance
# with the License. You may obtain a copy of the License at
#
#     http://www.apache.org/licenses/LICENSE-2.0
#
# Unless required by applicable law or agreed to in writing, software distributed under the License is distributed
# on an "AS IS" BASIS, WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied. See the License for
# the specific language governing permissions and limitations under the License.
# ---------------------------------------------------------------------------------------------------------------------

# Writes docs/README.nuget.md, the README of the package, from README.md: nuget.org shows Markdown without HTML and does
# not know the files of the repository, so the HTML is removed and the links become addresses of GitHub.
# scripts/pack.sh runs it: never edit docs/README.nuget.md by hand.
set -euo pipefail

cd "$(dirname "$0")/.."
export REPOSITORY="m1ksoftware/Plugin.Maui.BackgroundTransfer"

perl -0777 -pe '
	my $repository = $ENV{REPOSITORY};
	# The list of the contents: its links are for GitHub
	s/^## Contents\n.*?(?=^## )//ms;
	# The icon (nuget.org shows the one of the package) and the HTML around the title
	s/^<img [^>]*icon\.png[^>]*>\n+//m;
	s/^<\/?div[^>]*>\n+//mg;
	s/<br \/>$/\n/mg;
	s/^<img src="([^"]+)" alt="([^"]*)" \/>$/![$2]($1)/mg;
	# Links to a heading: the README on GitHub, as the headings here may have no address
	s/\]\((#[^)]+)\)/](https:\/\/github.com\/$repository$1)/g;
	# Relative links: images from the raw files, the others from the pages
	s/(!\[[^\]]*\])\((?!https?:|#)([^)]+)\)/$1(https:\/\/raw.githubusercontent.com\/$repository\/main\/$2)/g;
	s/(?<!!)(\[(?:[^\[\]]|\[[^\]]*\]\([^)]*\))*\])\((?!https?:|#)([^)]+)\)/$1(https:\/\/github.com\/$repository\/blob\/main\/$2)/g;
' README.md > docs/README.nuget.md

if grep -nE '</?(div|img|br|p|table)\b' docs/README.nuget.md; then
	echo "docs/README.nuget.md still has HTML: update scripts/nuget-readme.sh" >&2
	exit 1
fi
