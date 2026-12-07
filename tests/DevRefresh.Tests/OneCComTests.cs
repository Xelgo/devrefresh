using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;
using DevRefresh;
using Xunit;

namespace DevRefresh.Tests;

[SupportedOSPlatform("windows")]
public sealed class OneCComTests
{
    [Theory]
    [InlineData("181E893D-73A4-4722-B61D-D604B3D67D47")]
    [InlineData("BBAB44B3-6C80-43B1-AFEC-3094B12122BE")]
    [InlineData("8B7E3858-E7AB-44B6-9D1B-0047D22DE467")]
    public void ReadsClassFromSelectedUnregisteredLibraryInsteadOfAssumingPlatformVersion(string id)
    {
        using var fixture=new TypeLibrary(new Guid(id));
        Assert.Equal(new Guid(id),OneCCom.ReadConnectorClass(fixture.Path));
    }

    [Fact]
    public void SelectedLibrariesKeepTheirOwnClassEvenWhenLoadedInTheSameProcess()
    {
        var older=new Guid("181E893D-73A4-4722-B61D-D604B3D67D47");
        var newer=new Guid("BBAB44B3-6C80-43B1-AFEC-3094B12122BE");
        using var first=new TypeLibrary(older);
        using var second=new TypeLibrary(newer);
        Assert.Equal(older,OneCCom.ReadConnectorClass(first.Path));
        Assert.Equal(newer,OneCCom.ReadConnectorClass(second.Path));
        Assert.Equal(older,OneCCom.ReadConnectorClass(first.Path));
    }

    [Theory]
    [InlineData("OtherObject",TYPEKIND.TKIND_COCLASS)]
    [InlineData("COMConnector",TYPEKIND.TKIND_INTERFACE)]
    public void RejectsUnrelatedClassAndInterfaceEvenWithTheOldConnectorGuid(string name,TYPEKIND kind)
    {
        using var fixture=new TypeLibrary(new Guid("181E893D-73A4-4722-B61D-D604B3D67D47"),name,kind);
        var error=Assert.Throws<InputException>(()=>OneCCom.ReadConnectorClass(fixture.Path));
        Assert.Contains("не найден класс COMConnector",error.Message);
    }

    // Real, unregistered Windows type libraries exercise the native metadata reader.
    // The fixtures contain no executable 1C code and need no installed platform or SQL.
    sealed class TypeLibrary:IDisposable
    {
        readonly string directory=System.IO.Path.Combine(System.IO.Path.GetTempPath(),"DevRefreshComTests",Guid.NewGuid().ToString("N"));
        public string Path=>System.IO.Path.Combine(directory,"comcntr.dll");
        public TypeLibrary(Guid clsid,string name="COMConnector",TYPEKIND kind=TYPEKIND.TKIND_COCLASS)
        {
            Directory.CreateDirectory(directory);
            CreateTypeLib2(SYSKIND.SYS_WIN64,Path,out var library);
            try
            {
                library.SetName("DevRefreshConnectorFixture");
                var libraryId=Guid.NewGuid();library.SetGuid(ref libraryId);
                // A decoy before the connector prevents relying on a fixed type index.
                Add("UnrelatedClass",TYPEKIND.TKIND_COCLASS,Guid.NewGuid());
                Add(name,kind,clsid);
                library.SaveAllChanges();
                void Add(string typeName,TYPEKIND typeKind,Guid id)
                {
                    library.CreateTypeInfo(typeName,typeKind,out var type);
                    try{type.SetGuid(ref id);}
                    finally{Marshal.FinalReleaseComObject(type);}
                }
            }
            finally{Marshal.FinalReleaseComObject(library);}
        }
        public void Dispose()=>Directory.Delete(directory,true);
    }

    [DllImport("oleaut32",CharSet=CharSet.Unicode,PreserveSig=false)]
    static extern void CreateTypeLib2(SYSKIND kind,string path,out ICreateTypeLib library);

    [ComImport,Guid("00020406-0000-0000-C000-000000000046"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ICreateTypeLib
    {
        void CreateTypeInfo([MarshalAs(UnmanagedType.LPWStr)]string name,TYPEKIND kind,out ICreateTypeInfo type);
        void SetName([MarshalAs(UnmanagedType.LPWStr)]string name);
        void SetVersion(short major,short minor);
        void SetGuid(ref Guid guid);
        void SetDocString();void SetHelpFileName();void SetHelpContext();void SetLcid();void SetLibFlags();
        void SaveAllChanges();
    }
    [ComImport,Guid("00020405-0000-0000-C000-000000000046"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ICreateTypeInfo
    {
        void SetGuid(ref Guid guid);
    }
}
