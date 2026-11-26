// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Forms;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media.Imaging;
using Richasy.BiliKernel.Models.Appearance;
using Richasy.WinUIKernel.Share.Base;
using System.Text.RegularExpressions;

namespace BiliCopilot.UI.Controls.Components;

/// <summary>
/// 表情富文本.
/// </summary>
public sealed partial class EmoteTextBlock : LayoutUserControlBase
{
    private static readonly Regex EmoteRegex = new(@"(\[.*?\])", RegexOptions.Compiled);

    private bool _isUnloaded;

    /// <summary>
    /// <see cref="MaxLines"/> 的依赖属性.
    /// </summary>
    public static readonly DependencyProperty MaxLinesProperty =
        DependencyProperty.Register(nameof(MaxLines), typeof(int), typeof(EmoteTextBlock), new PropertyMetadata(4));

    /// <summary>
    /// <see cref="Text"/> 的依赖属性.
    /// </summary>
    public static readonly DependencyProperty TextProperty =
        DependencyProperty.Register(nameof(Text), typeof(EmoteText), typeof(EmoteTextBlock), new PropertyMetadata(default, new PropertyChangedCallback(OnTextChanged)));

    /// <summary>
    /// Initializes a new instance of the <see cref="EmoteTextBlock"/> class.
    /// </summary>
    public EmoteTextBlock() => InitializeComponent();

    /// <summary>
    /// 最大行数.
    /// </summary>
    public int MaxLines
    {
        get => (int)GetValue(MaxLinesProperty);
        set => SetValue(MaxLinesProperty, value);
    }

    /// <summary>
    /// 输入的文本.
    /// </summary>
    public EmoteText Text
    {
        get => (EmoteText)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    /// <inheritdoc/>
    protected override void OnControlLoaded()
    {
        _isUnloaded = false;
        InitializeContent();
    }

    /// <inheritdoc/>
    protected override void OnControlUnloaded()
    {
        // 关键修复：卸载阶段不再触碰带 x:Load 的元素。
        // 原实现是 `Gallery?.ItemsSource = default;`，而 Gallery 在 XAML 里带 x:Load="False"：
        // 属性 getter 会在控件已脱离可视化树时懒实例化 ItemsRepeater，导致布局失效回调抛
        // NullReferenceException，并经 LayoutUserControlBase.OnUnloaded 冒泡成全局未处理异常。
        // 评论/动态/收藏列表快速滚动时同一批控件会连续抛出上千次，最终把 UI 线程拖死，
        // 现象就是“播放视频中卡死，然后程序自动退出”。
        _isUnloaded = true;

        try
        {
            if (RichBlock is not null)
            {
                RichBlock.IsTextTrimmedChanged -= OnTextTrimChanged;
                RichBlock.Blocks.Clear();
            }

            if (FlyoutRichBlock is not null)
            {
                FlyoutRichBlock.Blocks.Clear();
            }

            if (Gallery is not null)
            {
                Gallery.ItemsSource = default;
            }
        }
        catch (Exception ex)
        {
            // 卸载路径上任何异常都不该继续向上抛，否则会变成进程级崩溃。
            System.Diagnostics.Debug.WriteLine($"EmoteTextBlock unload failed: {ex.Message}");
        }
    }

    private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not EmoteTextBlock instance || instance._isUnloaded)
        {
            // 卸载后仍可能收到依赖属性回调（列表回收时 DataContext 变更），
            // 此时构建 Inline / BitmapImage 只会泄漏并再次踩到布局失效。
            return;
        }

        if (e.NewValue is not null)
        {
            instance.InitializeContent();
        }
        else if (instance.RichBlock is not null)
        {
            instance.RichBlock.Blocks.Clear();
            instance.RichBlock.Visibility = Visibility.Collapsed;
        }

        instance.FlyoutRichBlock?.Blocks?.Clear();
    }

    private void InitializeContent()
    {
        var text = Text;
        if (text is null)
        {
            if (RichBlock is not null)
            {
                RichBlock.Blocks.Clear();
                RichBlock.Visibility = Visibility.Collapsed;
            }

            ResetGallery();
            return;
        }

        if (RichBlock is not null)
        {
            RichBlock.Blocks.Clear();
            var para = ParseText(text);
            if (para is not null)
            {
                RichBlock.Visibility = Visibility.Visible;
                RichBlock.Blocks.Add(para);
            }
            else
            {
                RichBlock.Visibility = Visibility.Collapsed;
            }

            CheckTextTrim();
        }

        if (text.Pictures?.Count > 0)
        {
            var gallery = Gallery;
            if (gallery is not null)
            {
                gallery.ItemsSource = text.Pictures;
                gallery.Visibility = Visibility.Visible;
            }
        }
        else
        {
            ResetGallery();
        }
    }

    private void ResetGallery()
    {
        var gallery = Gallery;
        if (gallery is not null)
        {
            gallery.ItemsSource = default;
            gallery.Visibility = Visibility.Collapsed;
        }
    }

    private void OnTextTrimChanged(RichTextBlock sender, IsTextTrimmedChangedEventArgs args)
        => CheckTextTrim();

    private Paragraph? ParseText(EmoteText text)
    {
        if (string.IsNullOrEmpty(text.Text))
        {
            return default;
        }

        var content = text.Text;
        var emotes = text.Emotes;
        var para = new Paragraph();

        if (emotes is not null && emotes.Count > 0)
        {
            // 有表情存在，进行处理.
            var splitContents = EmoteRegex.Split(content).Where(p => p.Length > 0).ToArray();
            foreach (var item in splitContents)
            {
                if (EmoteRegex.IsMatch(item))
                {
                    _ = emotes.TryGetValue(item, out var emoji);
                    if (emoji?.Uri is not null)
                    {
                        var inlineCon = new InlineUIContainer();
                        var img = new Image() { Width = 20, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 2, -4) };
                        var bitmap = new BitmapImage(emoji.Uri) { DecodePixelWidth = 40 };
                        img.Source = bitmap;
                        inlineCon.Child = img;
                        para.Inlines.Add(inlineCon);
                    }
                    else
                    {
                        para.Inlines.Add(new Run { Text = item });
                    }
                }
                else
                {
                    para.Inlines.Add(new Run { Text = item });
                }
            }
        }
        else
        {
            para.Inlines.Add(new Run { Text = content });
        }

        return para;
    }

    private void CheckTextTrim()
    {
        if (OverflowButton is null || RichBlock is null)
        {
            return;
        }

        OverflowButton.Visibility = RichBlock.IsTextTrimmed ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnImageTapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not BiliImage image)
        {
            return;
        }

        var pictures = Text?.Pictures;
        if (pictures is null || pictures.Count == 0)
        {
            return;
        }

        new GalleryWindow(image, [.. pictures]).Activate();
    }

    private void OnOverflowFlyoutOpened(object sender, object e)
    {
        if (FlyoutRichBlock is null)
        {
            return;
        }

        if (FlyoutRichBlock.Blocks.Count > 0)
        {
            return;
        }

        var text = Text;
        if (text is null)
        {
            return;
        }

        var para = ParseText(text);
        if (para is not null)
        {
            FlyoutRichBlock.Blocks.Add(para);
        }
    }
}
