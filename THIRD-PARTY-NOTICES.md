# Third-Party Notices

## 7-Zip

- **Upstream**: https://github.com/ip7z/7zip
- **Version**: 见 `third_party/7zip/7zip.lock.json`
- **Architecture**: x64
- **License**: GNU LGPL + BSD 3-clause + unRAR restriction (see License.txt)
- **Native files**: `third_party/7zip/win-x64/7z.exe`, `third_party/7zip/win-x64/7z.dll`
- **Shipped location**: `<AppBase>/Tools/7Zip/{7z.exe, 7z.dll, License.txt}`
- **Usage**: Runtime archive extraction (.7z/.zip) and SmartBP module packaging.

The application ships the official x64 7-Zip binaries. Users are not required to
install 7-Zip separately.

## Microsoft UI XAML (WinUI)

- **Upstream**: https://github.com/microsoft/microsoft-ui-xaml
- **Source commit**: `05009fb8fe064d9d002195bc9a53cdbd2eef3046`
- **Adapted code**: `Controls/Modern/Navigation/`, `Controls/Modern/SplitView/` and the overlay ScrollBar template in `ModernNavigationView.xaml` (WPF layout, selection, overflow, templates and motion).
- **License**: MIT

MIT License

    Copyright (c) Microsoft Corporation. All rights reserved.

    Permission is hereby granted, free of charge, to any person obtaining a copy
    of this software and associated documentation files (the "Software"), to deal
    in the Software without restriction, including without limitation the rights
    to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
    copies of the Software, and to permit persons to whom the Software is
    furnished to do so, subject to the following conditions:

    The above copyright notice and this permission notice shall be included in all
    copies or substantial portions of the Software.

    THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
    IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
    FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
    AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
    LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
    OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
    SOFTWARE
