using ButtonBase = System.Windows.Controls.Primitives.ButtonBase;
using Clipboard = System.Windows.Clipboard;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using Control = System.Windows.Controls.Control;
using Label = System.Windows.Controls.Label;
using ListBox = System.Windows.Controls.ListBox;
using Panel = System.Windows.Controls.Panel;
using TextBox = System.Windows.Controls.TextBox;
using RichTextBox = System.Windows.Controls.RichTextBox;
using ProgressBar = System.Windows.Controls.ProgressBar;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Orientation = System.Windows.Controls.Orientation;
using FontFamily = System.Windows.Media.FontFamily;
using Path = System.Windows.Shapes.Path;
using Point = System.Windows.Point;
using Size = System.Windows.Size;
using Image = System.Windows.Controls.Image;
using Brushes = System.Windows.Media.Brushes;
using Binding = System.Windows.Data.Binding;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace Hyperion.Windows.Desktop;

internal static class Palette
{
    public static void Apply(ResourceDictionary resources, Look look, bool linked, string? connectionAccent = null)
    {
        bool dark = look == Look.Dark || look == Look.System && SystemIsDark();
        void Color(string key, string value) => resources[key] = Brush(value);
        Color("Canvas", dark ? "#101010" : "#EDE9DF");
        resources["Paper"] = dark ? DarkPaper : Brush("#EDE9DF");
        Color("Surface", dark ? "#1B1B1A" : "#F8F5ED");
        Color("Raised", dark ? "#252523" : "#FFFFFF");
        Color("Hover", dark ? "#30302D" : "#E8E2D6");
        Color("Ink", dark ? "#EDE9DF" : "#181816");
        resources["NavPaper"] = dark ? CreamPaper : DarkPaper;
        resources["ButtonSurface"] = dark ? resources["Surface"] : DarkPaper;
        Color("NavInk", dark ? "#181816" : "#EDE9DF");
        Color("NavDanger", dark ? "#AD2525" : "#FF8B85");
        Color("ButtonInk", "#EDE9DF");
        Color("ButtonDanger", "#FF8B85");
        Color("Muted", dark ? "#B7B3A9" : "#57534B");
        Color("Line", dark ? "#45443F" : "#D1C9B9");
        Color("FolderSummaryMuted", dark ? "#57534B" : "#B7B3A9");
        Color("OverlayOutline", dark ? "#ADA89D" : "#A59E91");
        Color("Control", dark ? "#858176" : "#797469");
        var accent = linked && connectionAccent is { Length: 7 } && connectionAccent[0] == '#'
            && connectionAccent[1..].All(Uri.IsHexDigit) ? connectionAccent : "#F35D2B";
        Color("Accent", accent);
        Color("OnAccent", "#101010");
        Color("AccentHover", linked ? accent : dark ? "#FF7648" : "#E95626");
        Color("Focus", dark ? "#FF936C" : "#A53816");
        Color("SettingsSelection", dark ? "#F4C6B4" : "#493027");
        Color("Success", dark ? "#9DC59B" : "#315D34");
        Color("Warning", dark ? "#EDBF76" : "#78500C");
        Color("Danger", dark ? "#FF8B85" : "#AD2525");
        Color("Info", dark ? "#9DBCEB" : "#305B8D");
    }

    private static bool SystemIsDark()
    {
        using var key = Registry.CurrentUser.OpenSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("AppsUseLightTheme", 0) is not 1;
    }

    private static SolidColorBrush Brush(string value)
    {
        var result = new SolidColorBrush((Color)ColorConverter.ConvertFromString(value));
        result.Freeze();
        return result;
    }

    private static readonly SolidColorBrush CreamPaper = Brush("#EDE8DE");
    private static readonly ImageBrush DarkPaper = CreatePaper();

    private static ImageBrush CreatePaper()
    {
        const int size = 112;
        var pixels = new byte[size * size * 4];
        var random = new System.Random(33);
        for (int i = 0; i < pixels.Length; i += 4)
        {
            var gray = (byte)(14 + random.Next(10) + (random.Next(32) == 0 ? 11 : 0));
            pixels[i] = gray;
            pixels[i + 1] = gray;
            pixels[i + 2] = gray;
            pixels[i + 3] = 255;
        }
        var bitmap = BitmapSource.Create(size, size, 96, 96, PixelFormats.Bgra32, null, pixels, size * 4);
        bitmap.Freeze();
        var grain = new ImageBrush(bitmap)
        {
            TileMode = TileMode.Tile,
            ViewportUnits = BrushMappingMode.Absolute,
            Viewport = new Rect(0, 0, size, size)
        };
        grain.Freeze();
        return grain;
    }

    public static void Install(ResourceDictionary resources)
    {
        Apply(resources, Look.Dark, linked: false);
        resources["TerminalBackground"] = Brush("#101010");
        resources["TerminalInk"] = resources["Ink"];
        resources["TerminalTime"] = resources["Muted"];
        resources["TerminalInfo"] = resources["Info"];
        resources["TerminalWarning"] = resources["Warning"];
        resources["TerminalError"] = resources["Danger"];
        resources["InterfaceFont"] = Typography.Interface;
        resources["CardCornerRadius"] = new CornerRadius(9);
        resources.MergedDictionaries.Add((ResourceDictionary)XamlReader.Parse("""
<ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
  <Style x:Key="KeyboardFocus" TargetType="Control">
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate><Rectangle Margin="-2" Stroke="{DynamicResource Focus}" StrokeThickness="2" /></ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style TargetType="Button">
    <Setter Property="FontFamily" Value="{DynamicResource InterfaceFont}" />
    <Setter Property="FontWeight" Value="SemiBold" />
    <Setter Property="Foreground" Value="{DynamicResource ButtonInk}" />
    <Setter Property="Background" Value="{DynamicResource ButtonSurface}" />
    <Setter Property="BorderBrush" Value="{DynamicResource Control}" />
    <Setter Property="BorderThickness" Value="1" />
    <Setter Property="Padding" Value="12,5" />
    <Setter Property="MinHeight" Value="36" />
    <Setter Property="FocusVisualStyle" Value="{StaticResource KeyboardFocus}" />
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="Button">
          <Border x:Name="Frame" Background="{TemplateBinding Background}" BorderBrush="{TemplateBinding BorderBrush}"
                  BorderThickness="{TemplateBinding BorderThickness}" Padding="{TemplateBinding Padding}" SnapsToDevicePixels="True">
            <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center" RecognizesAccessKey="True"/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property="IsPressed" Value="True"><Setter TargetName="Frame" Property="Opacity" Value=".8" /></Trigger>
            <Trigger Property="IsEnabled" Value="False"><Setter TargetName="Frame" Property="Opacity" Value=".46" /></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style x:Key="PrimaryButton" TargetType="Button" BasedOn="{StaticResource {x:Type Button}}">
    <Setter Property="Foreground" Value="{DynamicResource OnAccent}" />
    <Setter Property="Background" Value="{DynamicResource Accent}" />
    <Setter Property="BorderBrush" Value="{DynamicResource Accent}" />
    <Style.Triggers><Trigger Property="IsMouseOver" Value="True"><Setter Property="Background" Value="{DynamicResource AccentHover}" /></Trigger></Style.Triggers>
  </Style>
  <Style x:Key="LightSurfaceFocus" TargetType="Control">
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate>
          <Border Margin="3" BorderThickness="1" BorderBrush="#A53816" />
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style x:Key="ActionFeedbackButton" TargetType="Button" BasedOn="{StaticResource {x:Type Button}}">
    <Setter Property="HorizontalContentAlignment" Value="Center" />
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="Button">
          <Border x:Name="Row" Background="{TemplateBinding Background}" BorderBrush="{TemplateBinding BorderBrush}"
                  BorderThickness="{TemplateBinding BorderThickness}" SnapsToDevicePixels="True">
            <VisualStateManager.VisualStateGroups>
              <VisualStateGroup x:Name="CommonStates">
                <VisualStateGroup.Transitions>
                  <VisualTransition GeneratedDuration="0:0:0.10" />
                  <VisualTransition To="Pressed" GeneratedDuration="0:0:0.04" />
                  <VisualTransition To="Disabled" GeneratedDuration="0:0:0" />
                </VisualStateGroup.Transitions>
                <VisualState x:Name="Normal">
                  <Storyboard>
                    <DoubleAnimation Storyboard.TargetName="Highlight" Storyboard.TargetProperty="Opacity" Duration="0:0:0" To="0" />
                    <DoubleAnimation Storyboard.TargetName="Label" Storyboard.TargetProperty="(UIElement.RenderTransform).(TranslateTransform.Y)"
                                     Duration="0:0:0" To="0" />
                  </Storyboard>
                </VisualState>
                <VisualState x:Name="MouseOver">
                  <Storyboard>
                    <DoubleAnimation Storyboard.TargetName="Highlight" Storyboard.TargetProperty="Opacity" Duration="0:0:0" To=".13" />
                    <DoubleAnimation Storyboard.TargetName="Label" Storyboard.TargetProperty="(UIElement.RenderTransform).(TranslateTransform.Y)"
                                     Duration="0:0:0" To="0" />
                  </Storyboard>
                </VisualState>
                <VisualState x:Name="Pressed">
                  <Storyboard>
                    <DoubleAnimation Storyboard.TargetName="Highlight" Storyboard.TargetProperty="Opacity" Duration="0:0:0" To=".28" />
                    <DoubleAnimation Storyboard.TargetName="Label" Storyboard.TargetProperty="(UIElement.RenderTransform).(TranslateTransform.Y)"
                                     Duration="0:0:0" To="1" />
                  </Storyboard>
                </VisualState>
                <VisualState x:Name="Disabled">
                  <Storyboard>
                    <DoubleAnimation Storyboard.TargetName="Highlight" Storyboard.TargetProperty="Opacity" Duration="0:0:0" To="0" />
                    <DoubleAnimation Storyboard.TargetName="Label" Storyboard.TargetProperty="(UIElement.RenderTransform).(TranslateTransform.Y)"
                                     Duration="0:0:0" To="0" />
                  </Storyboard>
                </VisualState>
              </VisualStateGroup>
            </VisualStateManager.VisualStateGroups>
            <Grid>
              <Border x:Name="Highlight" Background="{DynamicResource Accent}" Opacity="0" IsHitTestVisible="False" />
              <ContentPresenter x:Name="Label" Margin="{TemplateBinding Padding}" VerticalAlignment="Center"
                                HorizontalAlignment="{TemplateBinding HorizontalContentAlignment}" RecognizesAccessKey="True">
                <ContentPresenter.RenderTransform><TranslateTransform /></ContentPresenter.RenderTransform>
              </ContentPresenter>
            </Grid>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property="IsEnabled" Value="False">
              <Setter TargetName="Row" Property="Opacity" Value=".45" />
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style x:Key="ScaleFeedbackButton" TargetType="Button" BasedOn="{StaticResource {x:Type Button}}">
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="Button">
          <Grid x:Name="HitTarget" Background="Transparent">
            <VisualStateManager.VisualStateGroups>
              <VisualStateGroup x:Name="CommonStates">
                <VisualStateGroup.Transitions>
                  <VisualTransition GeneratedDuration="0:0:0.12" />
                  <VisualTransition To="Pressed" GeneratedDuration="0:0:0.05" />
                </VisualStateGroup.Transitions>
                <VisualState x:Name="Normal">
                  <Storyboard>
                    <DoubleAnimation Storyboard.TargetName="Face" Storyboard.TargetProperty="(UIElement.RenderTransform).(ScaleTransform.ScaleX)" To="1" Duration="0:0:0" />
                    <DoubleAnimation Storyboard.TargetName="Face" Storyboard.TargetProperty="(UIElement.RenderTransform).(ScaleTransform.ScaleY)" To="1" Duration="0:0:0" />
                  </Storyboard>
                </VisualState>
                <VisualState x:Name="MouseOver">
                  <Storyboard>
                    <DoubleAnimation Storyboard.TargetName="Face" Storyboard.TargetProperty="(UIElement.RenderTransform).(ScaleTransform.ScaleX)" To="1.06" Duration="0:0:0" />
                    <DoubleAnimation Storyboard.TargetName="Face" Storyboard.TargetProperty="(UIElement.RenderTransform).(ScaleTransform.ScaleY)" To="1.06" Duration="0:0:0" />
                  </Storyboard>
                </VisualState>
                <VisualState x:Name="Pressed">
                  <Storyboard>
                    <DoubleAnimation Storyboard.TargetName="Face" Storyboard.TargetProperty="(UIElement.RenderTransform).(ScaleTransform.ScaleX)" To=".94" Duration="0:0:0" />
                    <DoubleAnimation Storyboard.TargetName="Face" Storyboard.TargetProperty="(UIElement.RenderTransform).(ScaleTransform.ScaleY)" To=".94" Duration="0:0:0" />
                  </Storyboard>
                </VisualState>
              </VisualStateGroup>
            </VisualStateManager.VisualStateGroups>
            <Border x:Name="Face" Background="{TemplateBinding Background}" BorderBrush="{TemplateBinding BorderBrush}"
                    BorderThickness="{TemplateBinding BorderThickness}" Padding="{TemplateBinding Padding}"
                    IsHitTestVisible="False" SnapsToDevicePixels="True" RenderTransformOrigin="0.5,0.5">
              <Border.RenderTransform><ScaleTransform /></Border.RenderTransform>
              <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center" RecognizesAccessKey="True" />
            </Border>
          </Grid>
          <ControlTemplate.Triggers>
            <Trigger Property="IsEnabled" Value="False">
              <Setter TargetName="Face" Property="Opacity" Value=".46" />
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style x:Key="SettingsButton" TargetType="Button" BasedOn="{StaticResource ScaleFeedbackButton}">
    <Setter Property="Background" Value="{DynamicResource NavPaper}" />
    <Setter Property="Foreground" Value="{DynamicResource NavInk}" />
  </Style>
  <Style x:Key="SelectedSettingsButton" TargetType="Button" BasedOn="{StaticResource SettingsButton}">
    <Setter Property="Background" Value="{DynamicResource SettingsSelection}" />
    <Setter Property="BorderBrush" Value="{DynamicResource Focus}" />
  </Style>
  <Style x:Key="PrimaryFeedbackButton" TargetType="Button" BasedOn="{StaticResource ScaleFeedbackButton}">
    <Setter Property="Foreground" Value="{DynamicResource OnAccent}" />
    <Setter Property="Background" Value="{DynamicResource Accent}" />
    <Setter Property="BorderBrush" Value="{DynamicResource Accent}" />
  </Style>
  <Style x:Key="DangerFeedbackButton" TargetType="Button" BasedOn="{StaticResource ScaleFeedbackButton}">
    <Setter Property="Foreground" Value="{DynamicResource ButtonDanger}" />
  </Style>
  <DrawingBrush x:Key="NavDots" TileMode="Tile" Viewport="0,0,3,3" ViewportUnits="Absolute">
    <DrawingBrush.Drawing>
      <DrawingGroup>
        <GeometryDrawing Brush="Transparent">
          <GeometryDrawing.Geometry><RectangleGeometry Rect="0,0,3,3" /></GeometryDrawing.Geometry>
        </GeometryDrawing>
        <GeometryDrawing Brush="White">
          <GeometryDrawing.Geometry><EllipseGeometry Center="1.5,1.5" RadiusX=".42" RadiusY=".42" /></GeometryDrawing.Geometry>
        </GeometryDrawing>
      </DrawingGroup>
    </DrawingBrush.Drawing>
  </DrawingBrush>
  <Style x:Key="NavKeyboardFocus" TargetType="Control">
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate>
          <Border Margin="3" CornerRadius="5" BorderThickness="1" BorderBrush="{DynamicResource NavInk}" />
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <ControlTemplate x:Key="CardTemplate" TargetType="ButtonBase">
    <Grid Background="Transparent">
      <VisualStateManager.VisualStateGroups>
        <VisualStateGroup x:Name="CommonStates">
          <VisualStateGroup.Transitions>
            <VisualTransition GeneratedDuration="0:0:0.13">
              <VisualTransition.GeneratedEasingFunction><CubicEase EasingMode="EaseOut" /></VisualTransition.GeneratedEasingFunction>
            </VisualTransition>
            <VisualTransition To="Pressed" GeneratedDuration="0:0:0.065" />
            <VisualTransition From="Pressed" To="MouseOver" GeneratedDuration="0:0:0.19">
              <VisualTransition.GeneratedEasingFunction><BackEase EasingMode="EaseOut" Amplitude=".24" /></VisualTransition.GeneratedEasingFunction>
            </VisualTransition>
          </VisualStateGroup.Transitions>
          <VisualState x:Name="Normal" />
          <VisualState x:Name="MouseOver">
            <Storyboard>
              <DoubleAnimation Storyboard.TargetName="Card" Storyboard.TargetProperty="(UIElement.RenderTransform).(ScaleTransform.ScaleX)" Duration="0:0:0" To="1.035" />
              <DoubleAnimation Storyboard.TargetName="Card" Storyboard.TargetProperty="(UIElement.RenderTransform).(ScaleTransform.ScaleY)" Duration="0:0:0" To="1.035" />
            </Storyboard>
          </VisualState>
          <VisualState x:Name="Pressed">
            <Storyboard>
              <DoubleAnimation Storyboard.TargetName="Card" Storyboard.TargetProperty="(UIElement.RenderTransform).(ScaleTransform.ScaleX)" Duration="0:0:0" To=".945" />
              <DoubleAnimation Storyboard.TargetName="Card" Storyboard.TargetProperty="(UIElement.RenderTransform).(ScaleTransform.ScaleY)" Duration="0:0:0" To=".945" />
              <DoubleAnimation Storyboard.TargetName="Card" Storyboard.TargetProperty="Opacity" Duration="0:0:0" To=".91" />
            </Storyboard>
          </VisualState>
          <VisualState x:Name="Disabled">
            <Storyboard><DoubleAnimation Storyboard.TargetName="Card" Storyboard.TargetProperty="Opacity" Duration="0:0:0" To=".5" /></Storyboard>
          </VisualState>
        </VisualStateGroup>
      </VisualStateManager.VisualStateGroups>
      <Grid x:Name="CardOffset" IsHitTestVisible="False" RenderTransformOrigin="0.5,0.5">
        <Grid.RenderTransform>
          <TransformGroup><ScaleTransform /><TranslateTransform /></TransformGroup>
        </Grid.RenderTransform>
        <Border x:Name="Card" CornerRadius="{DynamicResource CardCornerRadius}" Background="{TemplateBinding Background}" Padding="9,8,9,9"
                RenderTransformOrigin="0.5,0.5">
          <Border.RenderTransform><ScaleTransform ScaleX="1" ScaleY="1" /></Border.RenderTransform>
          <Grid>
            <Grid.RowDefinitions>
              <RowDefinition Height="Auto" />
              <RowDefinition Height="*" />
            </Grid.RowDefinitions>
            <ContentPresenter HorizontalAlignment="Left" VerticalAlignment="Center" />
            <Grid Grid.Row="1" Margin="0,6,0,0" ClipToBounds="True">
              <Border Background="{TemplateBinding Foreground}" OpacityMask="{StaticResource NavDots}" Opacity=".25" />
              <Path Margin=".5" Data="M 0,5 V 0 H 6 M 84,0 H 90 V 5 M 90,95 V 100 H 84 M 6,100 H 0 V 95"
                    Stretch="Fill" Stroke="{TemplateBinding Foreground}" StrokeThickness=".75" Opacity=".68" />
              <ContentPresenter Content="{TemplateBinding Tag}" HorizontalAlignment="Center" VerticalAlignment="Center" />
            </Grid>
          </Grid>
        </Border>
      </Grid>
    </Grid>
    <ControlTemplate.Triggers>
      <Trigger Property="IsMouseOver" Value="True"><Setter Property="Panel.ZIndex" Value="1" /></Trigger>
      <Trigger Property="IsPressed" Value="True"><Setter Property="Panel.ZIndex" Value="2" /></Trigger>
    </ControlTemplate.Triggers>
  </ControlTemplate>
  <Style x:Key="NavButton" TargetType="Button">
    <Setter Property="FontFamily" Value="{DynamicResource InterfaceFont}" />
    <Setter Property="FontSize" Value="15" />
    <Setter Property="FontWeight" Value="Bold" />
    <Setter Property="Foreground" Value="{DynamicResource NavInk}" />
    <Setter Property="Background" Value="{DynamicResource NavPaper}" />
    <Setter Property="Width" Value="96" />
    <Setter Property="Height" Value="144" />
    <Setter Property="FocusVisualStyle" Value="{StaticResource NavKeyboardFocus}" />
    <Setter Property="Template" Value="{StaticResource CardTemplate}" />
  </Style>
  <Style x:Key="NavActive" TargetType="Button" BasedOn="{StaticResource NavButton}">
    <Setter Property="Background" Value="{DynamicResource Accent}" />
    <Setter Property="Foreground" Value="{DynamicResource OnAccent}" />
  </Style>
  <Style x:Key="StartSyncCard" TargetType="Button" BasedOn="{StaticResource NavActive}">
    <Setter Property="Width" Value="144" />
  </Style>
  <Style x:Key="EnableSyncCard" TargetType="ToggleButton">
    <Setter Property="FontFamily" Value="{DynamicResource InterfaceFont}" />
    <Setter Property="FontSize" Value="15" />
    <Setter Property="FontWeight" Value="Bold" />
    <Setter Property="Foreground" Value="{DynamicResource NavInk}" />
    <Setter Property="Background" Value="{DynamicResource NavPaper}" />
    <Setter Property="Width" Value="144" />
    <Setter Property="Height" Value="144" />
    <Setter Property="FocusVisualStyle" Value="{StaticResource NavKeyboardFocus}" />
    <Setter Property="Template" Value="{StaticResource CardTemplate}" />
    <Style.Triggers>
      <Trigger Property="IsChecked" Value="True">
        <Setter Property="Background" Value="{DynamicResource Accent}" />
        <Setter Property="Foreground" Value="{DynamicResource OnAccent}" />
      </Trigger>
    </Style.Triggers>
  </Style>
  <Style x:Key="DangerButton" TargetType="Button" BasedOn="{StaticResource {x:Type Button}}">
    <Setter Property="Foreground" Value="{DynamicResource ButtonDanger}" />
  </Style>
  <Style x:Key="ChromeKeyboardFocus" TargetType="Control">
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate>
          <Border Background="{DynamicResource Muted}" Width="12" Height="1"
                  VerticalAlignment="Bottom" HorizontalAlignment="Center" Margin="0,0,0,6" />
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style x:Key="ChromeButton" TargetType="Button" BasedOn="{StaticResource ScaleFeedbackButton}">
    <Setter Property="Background" Value="Transparent" />
    <Setter Property="Foreground" Value="{DynamicResource Ink}" />
    <Setter Property="BorderThickness" Value="0" />
    <Setter Property="Padding" Value="0" />
    <Setter Property="Width" Value="40" />
    <Setter Property="MinHeight" Value="34" />
    <Setter Property="FocusVisualStyle" Value="{StaticResource ChromeKeyboardFocus}" />
  </Style>
  <Style x:Key="OverviewBackButton" TargetType="Button" BasedOn="{StaticResource ScaleFeedbackButton}">
    <Setter Property="Width" Value="52" />
    <Setter Property="Height" Value="40" />
    <Setter Property="VerticalAlignment" Value="Center" />
    <Setter Property="Background" Value="Transparent" />
    <Setter Property="Foreground" Value="{DynamicResource Ink}" />
    <Setter Property="BorderThickness" Value="0" />
    <Setter Property="Padding" Value="0" />
    <Setter Property="FocusVisualStyle" Value="{StaticResource ChromeKeyboardFocus}" />
  </Style>
  <Style TargetType="CheckBox">
    <Setter Property="FontFamily" Value="{DynamicResource InterfaceFont}" />
    <Setter Property="Foreground" Value="{DynamicResource Ink}" />
    <Setter Property="MinHeight" Value="30" />
    <Setter Property="FocusVisualStyle" Value="{StaticResource KeyboardFocus}" />
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="CheckBox">
          <DockPanel Background="Transparent" VerticalAlignment="Center">
            <Border x:Name="Box" Width="18" Height="18" BorderThickness="1" BorderBrush="{DynamicResource Control}"
                    Background="{DynamicResource Surface}" Margin="0,0,8,0" VerticalAlignment="Center" DockPanel.Dock="Left">
              <Path x:Name="Tick" Visibility="Collapsed" Data="M 3,8 L 7,12 L 14,4"
                    Stroke="{DynamicResource OnAccent}" StrokeThickness="2" />
            </Border>
            <TextBlock Text="{TemplateBinding Content}" TextWrapping="Wrap" VerticalAlignment="Center"/>
          </DockPanel>
          <ControlTemplate.Triggers>
            <Trigger Property="IsChecked" Value="True">
              <Setter TargetName="Box" Property="Background" Value="{DynamicResource Focus}" />
              <Setter TargetName="Tick" Property="Visibility" Value="Visible" />
              <Setter TargetName="Tick" Property="Stroke" Value="{DynamicResource Canvas}" />
            </Trigger>
            <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="Box" Property="BorderBrush" Value="{DynamicResource Focus}" /></Trigger>
            <Trigger Property="IsEnabled" Value="False"><Setter Property="Opacity" Value=".46" /></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style TargetType="TextBox">
    <Setter Property="FontFamily" Value="{DynamicResource InterfaceFont}" />
    <Setter Property="Foreground" Value="{DynamicResource Ink}" />
    <Setter Property="CaretBrush" Value="{DynamicResource Ink}" />
    <Setter Property="Background" Value="{DynamicResource Surface}" />
    <Setter Property="BorderBrush" Value="{DynamicResource Control}" />
    <Setter Property="Padding" Value="9,4" />
    <Setter Property="MinHeight" Value="34" />
    <Setter Property="VerticalContentAlignment" Value="Center" />
    <Setter Property="ScrollViewer.HorizontalScrollBarVisibility" Value="Hidden" />
    <Setter Property="ScrollViewer.VerticalScrollBarVisibility" Value="Hidden" />
  </Style>
  <Style TargetType="ListBox">
    <Setter Property="FontFamily" Value="{DynamicResource InterfaceFont}" />
    <Setter Property="Foreground" Value="{DynamicResource Ink}" />
    <Setter Property="Background" Value="{DynamicResource Surface}" />
    <Setter Property="BorderBrush" Value="{DynamicResource Control}" />
    <Setter Property="Padding" Value="4" />
    <Setter Property="ScrollViewer.HorizontalScrollBarVisibility" Value="Disabled" />
    <Setter Property="ScrollViewer.VerticalScrollBarVisibility" Value="Hidden" />
    <Setter Property="ScrollViewer.PanningMode" Value="VerticalOnly" />
  </Style>
</ResourceDictionary>
"""));
    }
}
