using System;
using Android.App;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;
using MozUtil.Net;

namespace Moz_Avalonia.Android;

[Application]
public class AndroidApp : AvaloniaAndroidApplication<Moz_Avalonia.App>
{
    private AndroidNetworkPathPlatform? _networkPlatform;

    public AndroidApp(IntPtr javaReference, JniHandleOwnership transfer) 
        : base(javaReference, transfer) 
    {
    }

    public override void OnCreate()
    {
        base.OnCreate();
        _networkPlatform = new AndroidNetworkPathPlatform(this);
        NetworkPathPlatform.Register(_networkPlatform);
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        return base.CustomizeAppBuilder(builder)
            .WithInterFont();
    }
}
